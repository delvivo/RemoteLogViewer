using System.Collections.Concurrent;
using System.IO;

namespace RemoteLogViewer;

public enum SessionState { Connecting, Running, Waiting, Reconnecting, Error, Stopped }

/// Runtime of one session: connect share → tail → poll every 500 ms, reconnect every 5 s on I/O errors.
/// Lines go to Pending (background thread); the UI drains it in batches.
/// `date` resolves `{date:…}` placeholders; a session started on today follows the new day's file after midnight.
/// `from` (earlier than `date`) opens a range: every day's file from `from` to `date` is read whole, in order, in the same tab.
public class ActiveSession(SessionConfig config, DateTime? date = null, Func<DateTime>? today = null, DateTime? from = null)
{
    private readonly Func<DateTime> _today = today ?? (() => DateTime.Today);
    private readonly LineRules _rules = new(config); // built once: compiled regexes

    public SessionConfig Config { get; } = config;
    public DateTime? Date { get; private set; } = date?.Date;
    public DateTime? From { get; } = date != null && from?.Date < date.Value.Date ? from.Value.Date : null; // first day of a range, else null
    public bool FollowToday { get; } = date != null && date.Value.Date == (today ?? (() => DateTime.Today))().Date;
    public string? Alias { get; set; } // tab name chosen by the user for this open tab (not stored); null = the session's name
    public string Label => Alias ?? Config.Name;
    public string DisplayName => Date is not { } d ? Label : From is { } f ? $"{Label} · {f:yyyy-MM-dd} → {d:yyyy-MM-dd}" : $"{Label} · {d:yyyy-MM-dd}";
    public string Path => Date is { } d ? Config.ResolvePath(d, _today()) : Config.FullPath;
    public ConcurrentQueue<LogLine> Pending { get; } = new();
    public ConcurrentQueue<List<LogLine>> Older { get; } = new(); // blocks of earlier lines, to put at the top
    public bool CanLoadOlder => _canLoadOlder;
    public bool IsArchive => LogTailer.IsArchive(Path); // .gz: read once, read-only, no tail
    public bool ArchiveLoaded { get; private set; }     // a restart would only add the same lines again
    public const int ArchiveMaxLines = 100_000;         // same as the view buffer
    public const int DayMaxLines = 100_000;             // a range day (or a new day) is read from the start, capped like the view buffer
    public SessionState State { get; private set; } = SessionState.Stopped;
    public string StatusText => _statusArgs.Length == 0 ? L.T(_statusKey) : L.F(_statusKey, _statusArgs); // localized when read, so a language switch shows at once
    private string _statusKey = "Ferma";
    private object[] _statusArgs = [];
    public event Action? StateChanged; // raised on background thread

    private CancellationTokenSource? _cts;
    private LogLevel _last;
    private volatile bool _canLoadOlder;
    private int _olderRequest;
    private DateTime? _nextDay = date != null && from?.Date < date.Value.Date ? from.Value.Date : null; // next range day still to read

    /// Ask the loop (which owns the tailer) to read n lines before the oldest one read so far.
    public void RequestOlder(int n) => Interlocked.Exchange(ref _olderRequest, n);

    public void Start()
    {
        if (_cts != null && State is not (SessionState.Error or SessionState.Stopped)) return;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        Task.Run(() => Run(ct));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
    }

    private async Task Run(CancellationToken ct)
    {
        var share = Config.SharePath;
        var connected = false;
        var everRead = false;
        var fromStart = false; // a new day: read whole, lines are new
        var wholeDay = false;  // last day of a range: read whole, as history
        LogTailer? tailer = null;

        while (!ct.IsCancellationRequested)
        {
            var delay = 500;
            try
            {
                if (!connected)
                {
                    Set(everRead ? SessionState.Reconnecting : SessionState.Connecting, everRead ? "Riconnessione…" : "Connessione…");
                    if (!Config.IsLocal) SmbConnection.Connect(share, Config.UserName, SessionStore.Unprotect(Config.ProtectedPassword));
                    connected = true;
                }
                if (_nextDay != null)
                {
                    // Range: earlier days first, whole, as history. A day advances only once emitted, so a failure retries just that day.
                    for (var day = _nextDay.Value; day < Date; day = day.AddDays(1), _nextDay = day)
                    {
                        var p = Config.ResolvePath(day, _today());
                        if (!LogTailer.Exists(p)) { Marker(L.F("— {0:yyyy-MM-dd}: file non trovato —", day)); continue; }
                        Marker(L.F("— {0:yyyy-MM-dd} —", day));
                        Emit(LogTailer.IsArchive(p)
                            ? LogTailer.ReadArchive(LogTailer.Parts(p), Config.Encoding, DayMaxLines, out _)
                            : new LogTailer(p, Config.Encoding).ReadTail(DayMaxLines), history: true);
                    }
                    Marker(L.F("— {0:yyyy-MM-dd} —", Date!.Value));
                    _nextDay = null;
                    wholeDay = true;
                }
                if (IsArchive)
                {
                    var parts = LogTailer.Parts(Path);
                    if (parts.Count == 0) throw new FileNotFoundException(null, Path); // no {n} part yet: wait
                    var archive = LogTailer.ReadArchive(parts, Config.Encoding, ArchiveMaxLines, out var total);
                    if (total > archive.Count) Marker(L.F("— archivio: ultime {0:N0} righe di {1:N0} —", archive.Count, total));
                    Emit(archive, history: true);
                    ArchiveLoaded = true;
                    Set(SessionState.Stopped, "Archivio .gz in sola lettura ({0:N0} righe)", total);
                    break;
                }
                if (FollowToday && _today().Date != Date)
                {
                    // New day: switch to its file and read it from the start (capped like the view buffer).
                    // An undated current file keeps its path: the tailer sees the server's rotation by itself.
                    Date = _today().Date;
                    Marker(L.F("— nuovo giorno: {0:yyyy-MM-dd} —", Date));
                    if (!Config.CurrentUndated) { tailer = null; fromStart = true; }
                    StateChanged?.Invoke(); // tab title shows the date
                }
                if (tailer == null)
                {
                    var t = new LogTailer(Path, Config.Encoding);
                    Emit(t.ReadTail(fromStart || wholeDay ? DayMaxLines : Config.TailLines), history: !fromStart); // a new day's lines are new
                    tailer = t;
                    everRead = true;
                    fromStart = wholeDay = false;
                }
                else
                {
                    if (Interlocked.Exchange(ref _olderRequest, 0) is var n and > 0)
                    {
                        var last = LogLevel.None;
                        Older.Enqueue(tailer.ReadBefore(n).Select(l => LogLevels.Make(l, ref last, history: true, _rules)).ToList());
                    }
                    var lines = tailer.Poll(out var rotated);
                    if (State != SessionState.Running) Marker(L.T("— riconnesso —"));
                    if (rotated) Marker(L.T("— file troncato o ruotato: lettura dall'inizio —"));
                    Emit(lines, history: false);
                }
                Set(SessionState.Running, "Attiva");
                SetCanLoadOlder(tailer.HasOlder && From == null); // in a range, older lines of the last file would land above the earlier days
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException && connected)
            {
                // File not there (yet, or mid-rotation): wait for it.
                if (tailer != null) { Marker(L.T("— file scomparso, in attesa —")); tailer = null; }
                Set(SessionState.Waiting, "In attesa del file…");
                delay = 2000;
            }
            catch (Exception e) when (!everRead && e is SmbException or UnauthorizedAccessException or IOException)
            {
                // First connect failed: wrong credentials/path. No automatic retry.
                Set(SessionState.Error, e.Message);
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (State == SessionState.Running) Marker(L.F("— disconnesso: {0} —", e.Message));
                if (connected) { if (!Config.IsLocal) SmbConnection.Release(share); connected = false; }
                Set(SessionState.Reconnecting, "Disconnesso, nuovo tentativo tra 5 s ({0})", e.Message);
                delay = 5000;
            }
            catch (Exception e)
            {
                Set(SessionState.Error, e.Message);
                break;
            }

            if (State != SessionState.Running) SetCanLoadOlder(false);
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { break; }
        }

        if (connected && !Config.IsLocal) SmbConnection.Release(share);
        _canLoadOlder = false;
        if (State is not (SessionState.Error or SessionState.Stopped)) Set(SessionState.Stopped, "Ferma");
    }

    private void SetCanLoadOlder(bool value)
    {
        if (_canLoadOlder == value) return;
        _canLoadOlder = value;
        StateChanged?.Invoke();
    }

    private void Emit(List<string> lines, bool history)
    {
        foreach (var l in lines) Pending.Enqueue(LogLevels.Make(l, ref _last, history, _rules));
    }

    private void Marker(string text) => Pending.Enqueue(new LogLine(text, LogLevel.None, true));

    /// `key` is the Italian text (translated on read); `args` fill its placeholders.
    private void Set(SessionState state, string key, params object[] args)
    {
        if (State == state && _statusKey == key && _statusArgs.SequenceEqual(args)) return;
        State = state;
        (_statusKey, _statusArgs) = (key, args);
        StateChanged?.Invoke();
    }
}
