using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DateiSpalter9000.Services;
using Microsoft.Win32;

namespace DateiSpalter9000;

public partial class MainWindow : Window
{
    private readonly FfmpegService _ffmpeg = new();
    private string? _inputFile;
    private MediaInfo? _mediaInfo;
    private CancellationTokenSource? _cts;

    private readonly DispatcherTimer _timelineTimer;
    private bool _isPlaying;
    private bool _timelineFromTimer;   // unterscheidet Timer-Update von Nutzer-Interaktion an der Timeline

    public MainWindow()
    {
        InitializeComponent();
        _timelineTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timelineTimer.Tick += TimelineTimer_Tick;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            await LoadFileAsync(files[0]);
    }

    private async void PickFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Aufnahme auswählen",
            Filter = "Video/Audio|*.mp4;*.mkv;*.mov;*.avi;*.ts;*.m4a;*.mp3;*.wav;*.flac;*.aac;*.ogg;*.opus;*.webm|Alle Dateien|*.*",
        };
        if (dlg.ShowDialog() == true)
            await LoadFileAsync(dlg.FileName);
    }

    private async Task LoadFileAsync(string path)
    {
        if (!File.Exists(path))
        {
            MessageBox.Show(this, "Die Datei wurde nicht gefunden.", "DateiSpalter9000", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        StatusText.Text = "Lese Datei-Informationen…";
        try
        {
            _mediaInfo = await _ffmpeg.ProbeAsync(path);
        }
        catch (Exception ex)
        {
            _inputFile = null;
            _mediaInfo = null;
            StartButton.IsEnabled = false;
            StatusText.Text = "";
            MessageBox.Show(this, ex.Message, "Datei konnte nicht gelesen werden", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _inputFile = path;
        FileNameText.Text = Path.GetFileName(path);
        FileInfoText.Text = $"Dauer: {FormatDuration(_mediaInfo.Duration)}   Größe: {FormatSize(_mediaInfo.SizeBytes)}";
        OutputDirBox.Text = Path.Combine(
            Path.GetDirectoryName(path)!,
            Path.GetFileNameWithoutExtension(path) + "_Teile");
        StartButton.IsEnabled = true;
        StatusText.Text = "";
        Progress.Value = 0;

        LoadPreview(path);
    }

    // ---- Vorschau / Player ------------------------------------------------

    private void LoadPreview(string path)
    {
        StopPlayback();
        PreviewGroup.Visibility = Visibility.Visible;
        AudioHint.Visibility = Visibility.Collapsed;
        Timeline.IsEnabled = false;
        PlayPauseButton.IsEnabled = false;
        CurrentTimeText.Text = "0:00";
        TotalTimeText.Text = FormatClock(_mediaInfo!.Duration);
        SpeedBox.SelectedIndex = 0;

        _timelineFromTimer = true;
        Timeline.Value = 0;
        _timelineFromTimer = false;

        Player.Stop();
        Player.SpeedRatio = 1;
        Player.Source = new Uri(path);
        // ScrubbingEnabled rendert das erste Bild, sobald die Position gesetzt wird
        Player.Position = TimeSpan.Zero;
    }

    private void Player_MediaOpened(object sender, RoutedEventArgs e)
    {
        var duration = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan : _mediaInfo?.Duration ?? TimeSpan.Zero;
        Timeline.Maximum = Math.Max(0.001, duration.TotalSeconds);
        TotalTimeText.Text = FormatClock(duration);
        Timeline.IsEnabled = true;
        PlayPauseButton.IsEnabled = true;
        AudioHint.Visibility = Player.HasVideo ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Player_MediaEnded(object sender, RoutedEventArgs e)
    {
        Player.Pause();
        Player.Position = TimeSpan.Zero;
        SetPlaying(false);
        _timelineTimer.Stop();
        UpdateTimelineFromPlayer();
    }

    private void Player_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        // Kein harter Fehler: Aufteilen läuft über ffmpeg unabhängig von der Vorschau
        PreviewGroup.Visibility = Visibility.Collapsed;
        _timelineTimer.Stop();
        StatusText.Text = "Vorschau nicht verfügbar (fehlender Codec) – Aufteilen funktioniert trotzdem.";
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_inputFile is null) return;
        if (_isPlaying)
        {
            Player.Pause();
            _timelineTimer.Stop();
            SetPlaying(false);
        }
        else
        {
            Player.Play();
            _timelineTimer.Start();
            SetPlaying(true);
        }
    }

    private void SpeedBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SpeedBox.SelectedItem is ComboBoxItem item &&
            double.TryParse((string)item.Tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio))
        {
            Player.SpeedRatio = ratio;
        }
    }

    private void Timeline_ValueChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<double> e)
    {
        CurrentTimeText.Text = FormatClock(TimeSpan.FromSeconds(e.NewValue));
        if (_timelineFromTimer) return;         // Update kam vom Timer, nicht vom Nutzer
        if (_inputFile is null) return;
        Player.Position = TimeSpan.FromSeconds(e.NewValue);   // Klick/Ziehen springt (und scrubbt) sofort
    }

    private void TimelineTimer_Tick(object? sender, EventArgs e) => UpdateTimelineFromPlayer();

    private void UpdateTimelineFromPlayer()
    {
        if (!Player.NaturalDuration.HasTimeSpan) return;
        _timelineFromTimer = true;
        Timeline.Value = Math.Min(Timeline.Maximum, Player.Position.TotalSeconds);
        _timelineFromTimer = false;
    }

    private void SetPlaying(bool playing)
    {
        _isPlaying = playing;
        PlayPauseButton.Content = playing ? "⏸ Pause" : "▶ Wiedergabe";
    }

    private void StopPlayback()
    {
        _timelineTimer.Stop();
        try { Player.Stop(); } catch { }
        SetPlaying(false);
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _timelineTimer.Stop();
        _cts?.Cancel();
        try { Player.Close(); } catch { }
    }

    private void PickOutputDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Zielordner wählen" };
        if (Directory.Exists(OutputDirBox.Text))
            dlg.InitialDirectory = OutputDirBox.Text;
        if (dlg.ShowDialog() == true)
            OutputDirBox.Text = dlg.FolderName;
    }

    private double? GetLengthSeconds()
    {
        if (!double.TryParse(LengthMinutesBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) || minutes <= 0)
        {
            MessageBox.Show(this, "Bitte eine gültige Länge in Minuten angeben.", "DateiSpalter9000", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        return minutes * 60;
    }

    private double? GetMaxMb()
    {
        if (!double.TryParse(SizeMbBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var mb) || mb <= 0)
        {
            MessageBox.Show(this, "Bitte eine gültige Größe in MB angeben.", "DateiSpalter9000", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        if (_mediaInfo!.BytesPerSecond <= 0)
        {
            MessageBox.Show(this, "Die Bitrate der Datei konnte nicht ermittelt werden – bitte nach Länge teilen.", "DateiSpalter9000", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        return mb;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_inputFile is null || _mediaInfo is null) return;

        var bySize = BySizeRadio.IsChecked == true;
        double? maxMb = null, lengthSeconds = null;
        if (bySize) { maxMb = GetMaxMb(); if (maxMb is null) return; }
        else { lengthSeconds = GetLengthSeconds(); if (lengthSeconds is null) return; }

        var outputDir = OutputDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            MessageBox.Show(this, "Bitte einen Zielordner angeben.", "DateiSpalter9000", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_isPlaying)
        {
            Player.Pause();
            _timelineTimer.Stop();
            SetPlaying(false);
        }

        SetBusy(true);
        _cts = new CancellationTokenSource();
        var progress = new Progress<double>(p => Progress.Value = p * 100);

        try
        {
            StatusText.Text = "Teile Datei auf…";
            SplitResult result;
            var hinweis = "";
            if (bySize)
            {
                Action<int> anlauf = versuch =>
                {
                    if (versuch > 1)
                        StatusText.Text = $"Teile über dem Limit – schneide neu ({versuch}. Anlauf, engerer Abschlag)…";
                };
                var sized = await _ffmpeg.SplitToMaxSizeAsync(_inputFile, outputDir, maxMb!.Value, _mediaInfo, progress, anlauf, _cts.Token);
                result = new SplitResult(sized.Parts);
                if (sized.PartsOverLimit > 0)
                    hinweis = $" Achtung: {sized.PartsOverLimit} Teil(e) liegen trotz {sized.Attempts} Anläufen über {maxMb.Value:0.#} MB.";
                else if (sized.Attempts > 1)
                    hinweis = $" ({sized.Attempts} Anläufe nötig, Bitrate schwankte stark.)";
            }
            else
            {
                result = await _ffmpeg.SplitAsync(_inputFile, outputDir, lengthSeconds!.Value, _mediaInfo.Duration, progress, _cts.Token);
            }

            StatusText.Text = "Setze Zeitstempel…";
            await _ffmpeg.ApplyChronologicalTimestampsAsync(_inputFile, result.Parts, _cts.Token);

            StatusText.Text = $"Fertig: {result.Parts.Count} Teile in \"{outputDir}\".{hinweis}";
            System.Diagnostics.Process.Start("explorer.exe", $"\"{outputDir}\"");
        }
        catch (OperationCanceledException)
        {
            Progress.Value = 0;
            StatusText.Text = "Abgebrochen – unfertige Teile wurden gelöscht.";
        }
        catch (Exception ex)
        {
            Progress.Value = 0;
            StatusText.Text = "Fehler beim Aufteilen.";
            MessageBox.Show(this, ex.Message, "Fehler", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetBusy(false);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void SetBusy(bool busy)
    {
        StartButton.IsEnabled = !busy && _inputFile is not null;
        CancelButton.IsEnabled = busy;
        ByLengthRadio.IsEnabled = !busy;
        BySizeRadio.IsEnabled = !busy;
        LengthMinutesBox.IsEnabled = !busy;
        SizeMbBox.IsEnabled = !busy;
        OutputDirBox.IsEnabled = !busy;
    }

    private static string FormatClock(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours}:{d.Minutes:D2}:{d.Seconds:D2}" : $"{d.Minutes}:{d.Seconds:D2}";

    private static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1 ? $"{(int)d.TotalHours}:{d.Minutes:D2}:{d.Seconds:D2} h" : $"{d.Minutes}:{d.Seconds:D2} min";

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F2} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F1} MB",
        _ => $"{bytes / 1024.0:F0} KB",
    };
}
