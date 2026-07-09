using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DateiSpalter9000.Services;

public record MediaInfo(TimeSpan Duration, long SizeBytes)
{
    public double BytesPerSecond => Duration.TotalSeconds > 0 ? SizeBytes / Duration.TotalSeconds : 0;
}

public record SplitResult(IReadOnlyList<string> Parts);

public record SizeSplitResult(IReadOnlyList<string> Parts, int Attempts, int PartsOverLimit);

public class FfmpegService
{
    /// <summary>Start-Sicherheitsabschlag für die Größe→Dauer-Rechnung.</summary>
    public const double DefaultSafetyFactor = 0.95;

    /// <summary>Sucht ffmpeg/ffprobe im PATH. Wirft eine aussagekräftige Exception, wenn nichts gefunden wird.</summary>
    public static string FindTool(string name)
    {
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        foreach (var dir in paths)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var candidate = Path.Combine(dir.Trim(), name + ".exe");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(
            $"{name}.exe wurde nicht gefunden. Bitte FFmpeg installieren (z.B. \"winget install Gyan.FFmpeg\") und sicherstellen, dass es im PATH liegt.");
    }

    /// <summary>
    /// Rechnet eine Zielgröße (MB) über die mittlere Bitrate in eine Segmentdauer (Sekunden) um.
    /// Der Sicherheitsabschlag kompensiert, dass Keyframe-Schnitte die Teile eher vergrößern.
    /// Ergebnis ist mindestens 1 Sekunde.
    /// </summary>
    public static double SecondsForTargetSize(double targetMb, double bytesPerSecond, double safetyFactor = DefaultSafetyFactor)
    {
        if (targetMb <= 0) throw new ArgumentOutOfRangeException(nameof(targetMb));
        if (bytesPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(bytesPerSecond));
        var seconds = targetMb * 1024 * 1024 / bytesPerSecond * safetyFactor;
        return Math.Max(1, seconds);
    }

    /// <summary>
    /// Breite der Nullpolsterung für die Teilnummern, damit sie alphabetisch = chronologisch sortieren.
    /// Mindestens 3 Stellen (…_teil001).
    /// </summary>
    public static int ComputePadWidth(TimeSpan totalDuration, double segmentSeconds)
    {
        if (segmentSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(segmentSeconds));
        var estimatedParts = Math.Max(1, (int)Math.Ceiling(totalDuration.TotalSeconds / segmentSeconds));
        return Math.Max(3, estimatedParts.ToString().Length);
    }

    /// <summary>
    /// Zieht den Sicherheitsabschlag enger, nachdem ein Teil über dem Limit lag.
    /// Die mittlere Bitrate unterschätzt Bitrate-Spitzen (z.B. Bildschirmaufnahmen:
    /// Standbild vs. Scrollen), deshalb wird der Faktor so skaliert, dass der größte
    /// Teil unter das Limit gepasst hätte, mit 2 % Extra-Puffer. Untergrenze 0.05,
    /// damit die Segmentdauer nicht gegen null läuft.
    /// </summary>
    public static double NextSafetyFactor(double currentFactor, long largestPartBytes, long limitBytes)
    {
        if (currentFactor <= 0) throw new ArgumentOutOfRangeException(nameof(currentFactor));
        if (largestPartBytes <= 0) throw new ArgumentOutOfRangeException(nameof(largestPartBytes));
        if (limitBytes <= 0) throw new ArgumentOutOfRangeException(nameof(limitBytes));

        var scale = Math.Min(0.98, (double)limitBytes / largestPartBytes * 0.98);
        return Math.Max(0.05, currentFactor * scale);
    }

    public async Task<MediaInfo> ProbeAsync(string file, CancellationToken ct = default)
    {
        var ffprobe = FindTool("ffprobe");
        var psi = new ProcessStartInfo(ffprobe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-v"); psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-print_format"); psi.ArgumentList.Add("json");
        psi.ArgumentList.Add("-show_format");
        psi.ArgumentList.Add(file);

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe konnte die Datei nicht lesen:\n{stderr}");

        using var doc = JsonDocument.Parse(stdout);
        var format = doc.RootElement.GetProperty("format");
        var duration = TimeSpan.FromSeconds(double.Parse(format.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture));
        var size = long.Parse(format.GetProperty("size").GetString()!, CultureInfo.InvariantCulture);
        return new MediaInfo(duration, size);
    }

    /// <summary>
    /// Teilt die Datei verlustfrei (Stream-Copy) in Segmente von ca. <paramref name="segmentSeconds"/> Sekunden.
    /// Schnitte liegen auf Keyframes, die Teile können daher etwas länger ausfallen.
    /// </summary>
    public async Task<SplitResult> SplitAsync(
        string inputFile,
        string outputDir,
        double segmentSeconds,
        TimeSpan totalDuration,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var ffmpeg = FindTool("ffmpeg");
        Directory.CreateDirectory(outputDir);

        var baseName = Path.GetFileNameWithoutExtension(inputFile);
        var ext = Path.GetExtension(inputFile);
        var padWidth = ComputePadWidth(totalDuration, segmentSeconds);
        // % im Dateinamen würde ffmpeg als Platzhalter deuten
        var patternBase = baseName.Replace("%", "%%");
        var outputPattern = Path.Combine(outputDir, $"{patternBase}_teil%0{padWidth}d{ext}");

        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-nostats");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(inputFile);
        psi.ArgumentList.Add("-map"); psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("segment");
        psi.ArgumentList.Add("-segment_time"); psi.ArgumentList.Add(segmentSeconds.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-segment_start_number"); psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-reset_timestamps"); psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-progress"); psi.ArgumentList.Add("pipe:1");
        psi.ArgumentList.Add(outputPattern);

        using var proc = Process.Start(psi)!;
        var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync(ct)) is not null)
            {
                // ffmpeg meldet den Fortschritt als key=value-Zeilen; out_time_us ist in Mikrosekunden
                if (line.StartsWith("out_time_us=") &&
                    long.TryParse(line["out_time_us=".Length..], out var us) &&
                    totalDuration.TotalSeconds > 0)
                {
                    progress?.Report(Math.Min(1.0, us / 1_000_000.0 / totalDuration.TotalSeconds));
                }
            }
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            CleanupParts(outputDir, patternBase, padWidth, ext);
            throw;
        }

        if (proc.ExitCode != 0)
        {
            var stderr = await stderrTask;
            CleanupParts(outputDir, patternBase, padWidth, ext);
            throw new InvalidOperationException($"ffmpeg ist fehlgeschlagen (Exitcode {proc.ExitCode}):\n{Tail(stderr, 1500)}");
        }

        var parts = Directory.GetFiles(outputDir, $"{baseName}_teil*{ext}")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (parts.Count == 0)
            throw new InvalidOperationException("ffmpeg hat keine Ausgabedateien erzeugt.");

        progress?.Report(1.0);
        return new SplitResult(parts);
    }

    /// <summary>
    /// Teilt auf eine maximale Teilgröße und misst nach: Liegen Teile über dem Limit
    /// (Bitrate-Spitzen bei variabler Bitrate reichen über die mittlere Bitrate hinaus),
    /// wird mit engerem Sicherheitsabschlag komplett neu geschnitten – bis alle Teile
    /// passen oder <paramref name="maxAttempts"/> erreicht ist. <c>PartsOverLimit</c>
    /// im Ergebnis meldet, ob am Ende noch Teile über dem Limit liegen.
    /// </summary>
    public async Task<SizeSplitResult> SplitToMaxSizeAsync(
        string inputFile,
        string outputDir,
        double maxMb,
        MediaInfo info,
        IProgress<double>? progress,
        Action<int>? attemptStarted,
        CancellationToken ct,
        int maxAttempts = 3)
    {
        if (maxMb <= 0) throw new ArgumentOutOfRangeException(nameof(maxMb));
        if (maxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maxAttempts));

        var limitBytes = (long)(maxMb * 1024 * 1024);
        var factor = DefaultSafetyFactor;

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            attemptStarted?.Invoke(attempt);

            var segmentSeconds = SecondsForTargetSize(maxMb, info.BytesPerSecond, factor);
            var result = await SplitAsync(inputFile, outputDir, segmentSeconds, info.Duration, progress, ct);

            var oversized = result.Parts.Where(p => new FileInfo(p).Length > limitBytes).ToList();
            if (oversized.Count == 0 || attempt == maxAttempts)
                return new SizeSplitResult(result.Parts, attempt, oversized.Count);

            factor = NextSafetyFactor(factor, oversized.Max(p => new FileInfo(p).Length), limitBytes);
            // Alte Teile weg, bevor neu geschnitten wird: der nächste Anlauf erzeugt mehr
            // Teile, und bei geänderter Nummern-Polsterung blieben sonst Reste liegen.
            foreach (var part in result.Parts)
                File.Delete(part);
        }
    }

    /// <summary>
    /// Setzt Erstell- und Änderungsdatum der Teile so, dass sie im Explorer
    /// auch nach Datum sortiert in chronologischer Reihenfolge erscheinen:
    /// Teil-Datum = Originaldatum + Startversatz des Teils in der Aufnahme.
    /// </summary>
    public async Task ApplyChronologicalTimestampsAsync(string originalFile, IReadOnlyList<string> parts, CancellationToken ct)
    {
        var origCreation = File.GetCreationTime(originalFile);
        var offset = TimeSpan.Zero;

        foreach (var part in parts)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan partDuration;
            try
            {
                partDuration = (await ProbeAsync(part, ct)).Duration;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                partDuration = TimeSpan.Zero; // Datum bleibt trotzdem monoton steigend
            }

            var start = origCreation + offset;
            File.SetCreationTime(part, start);
            File.SetLastWriteTime(part, start + partDuration);
            offset += partDuration > TimeSpan.Zero ? partDuration : TimeSpan.FromSeconds(1);
        }
    }

    private static void CleanupParts(string outputDir, string patternBase, int padWidth, string ext)
    {
        try
        {
            var prefix = patternBase.Replace("%%", "%") + "_teil";
            foreach (var f in Directory.GetFiles(outputDir, $"{prefix}*{ext}"))
                File.Delete(f);
        }
        catch { /* Aufräumen ist Best Effort */ }
    }

    private static string Tail(string text, int maxChars) =>
        text.Length <= maxChars ? text : "…" + text[^maxChars..];
}
