using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RemoteLogViewer;

/// Asks which day (or range of days) to open for a session whose path contains `{date:…}`.
/// Checks which days of the displayed month have a file and greys out the missing ones. Not BlackoutDates: a range could not span them.
public partial class DateDialog : Window
{
    private readonly SessionConfig _config;
    private readonly Dictionary<DateTime, bool> _exists = [];
    private readonly HashSet<DateTime> _probedMonths = [];
    private readonly Task<string?> _connect; // null = connected, otherwise the error

    public DateTime SelectedDate => Cal.SelectedDates.Max().Date; // last day: the one that is tailed
    public DateTime? From => Cal.SelectedDates.Count > 1 ? Cal.SelectedDates.Min().Date : null;

    /// `config` must already have its credential applied (`WithCredential`).
    public DateDialog(SessionConfig config)
    {
        InitializeComponent();
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(L.Lang); // calendar month/day names
        _config = config;
        Title = L.F("Avvia \"{0}\"", config.Name);
        _connect = Task.Run(() =>
        {
            try { SmbConnection.Connect(config.SharePath, config.UserName, SessionStore.Unprotect(config.ProtectedPassword)); return null; }
            catch (Exception ex) { return ex.Message; }
        });
        Closed += async (_, _) => { if (await _connect == null) SmbConnection.Release(config.SharePath); };
        Cal.SelectedDate = Cal.DisplayDate = DateTime.Today;
        Loaded += (_, _) => { Cal.Focus(); Probe(); };
    }

    private async void Probe()
    {
        var month = new DateTime(Cal.DisplayDate.Year, Cal.DisplayDate.Month, 1);
        if (Cal.DisplayMode != CalendarMode.Month || !_probedMonths.Add(month)) return;
        Status.Text = L.T("Verifica dei file disponibili…");
        if (await _connect is { } error) { Status.Text = L.F("Impossibile verificare i file: {0}", error); return; }

        var days = Enumerable.Range(0, DateTime.DaysInMonth(month.Year, month.Month)).Select(i => month.AddDays(i)).ToList();
        // ponytail: one existence check per day ({n}: one listing), works for any placeholder position/format; ~31 SMB stats per month
        var found = await Task.Run(() => days.AsParallel().WithDegreeOfParallelism(8)
            .Select(d => (d, LogTailer.Exists(_config.ResolvePath(d)))).ToList());
        foreach (var (d, ok) in found) _exists[d] = ok;
        Cal.CalendarDayButtonStyle = MissingStyle(); // a new instance re-applies the style, so the converter runs again
        Status.Text = L.T("I giorni in grigio non hanno un file di log.");
        UpdatePreview();
    }

    private Style MissingStyle()
    {
        var style = new Style(typeof(System.Windows.Controls.Primitives.CalendarDayButton));
        var missing = new DataTrigger { Binding = new System.Windows.Data.Binding { Converter = new MissingDay(_exists) }, Value = true };
        missing.Setters.Add(new Setter(OpacityProperty, 0.35));
        style.Triggers.Add(missing);
        return style;
    }

    private sealed class MissingDay(Dictionary<DateTime, bool> exists) : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type t, object p, System.Globalization.CultureInfo c) => value is DateTime d && exists.TryGetValue(d.Date, out var ok) && !ok;
        public object ConvertBack(object value, Type t, object p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
    }

    private void Cal_DisplayDateChanged(object? sender, CalendarDateChangedEventArgs e) => Probe();
    private void Cal_DisplayModeChanged(object? sender, CalendarModeChangedEventArgs e) => Probe();

    private void Cal_SelectedDatesChanged(object? sender, SelectionChangedEventArgs e) => UpdatePreview();

    // Calendar keeps mouse capture after a click, so the next click on a button would be swallowed.
    private void Cal_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (Mouse.Captured is System.Windows.Controls.Primitives.CalendarItem) Mouse.Capture(null);
    }

    private void UpdatePreview()
    {
        OkButton.IsEnabled = Cal.SelectedDate != null;
        if (Cal.SelectedDate == null) { Preview.Text = L.T("Scegli una data."); return; }
        var d = SelectedDate;
        if (From is { } f)
        {
            var days = (d - f).Days + 1;
            var missing = Enumerable.Range(0, days).Count(i => _exists.TryGetValue(f.AddDays(i), out var e) && !e);
            Preview.Text = L.F("{0} giorni, dal {1:yyyy-MM-dd} al {2:yyyy-MM-dd}: i file vengono letti per intero, in ordine.", days, f, d)
                + (missing > 0 ? L.F(" {0} giorni senza file verranno saltati.", missing) : "")
                + "\n" + L.F("Anteprima: {0}", _config.ResolvePath(d));
            return;
        }
        var note = _exists.TryGetValue(d, out var ok) ? ok ? L.T(" (file presente)") : L.T(" (file non trovato: la sessione resterà in attesa)") : "";
        Preview.Text = L.F("Anteprima: {0}", _config.ResolvePath(d)) + note;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Cal.SelectedDate != null) DialogResult = true;
    }
}
