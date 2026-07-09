using System.Diagnostics;
using System.IO;
using DateiSpalter9000.Services;
using Xunit;

namespace DateiSpalter9000.Tests;

/// <summary>
/// End-to-End-Tests gegen ein echtes ffmpeg/ffprobe. Ist keins im PATH,
/// werden die Tests übersprungen (SkippableFact) statt fehlzuschlagen.
/// </summary>
public sealed class FfmpegIntegrationTests : IDisposable
{
    private readonly string _workDir;
    private readonly FfmpegService _svc = new();

    public FfmpegIntegrationTests()
    {
        _workDir = Path.Combine(Path.GetTempPath(), "DateiSpalter9000_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workDir, recursive: true); } catch { /* Aufräumen ist Best Effort */ }
    }

    private static bool FfmpegAvailable()
    {
        try { FfmpegService.FindTool("ffmpeg"); FfmpegService.FindTool("ffprobe"); return true; }
        catch { return false; }
    }

    /// <summary>Erzeugt ein Testvideo mit Ton der gewünschten Länge über ffmpeg-Testquellen.</summary>
    private string GenerateTestVideo(int seconds)
    {
        var ffmpeg = FfmpegService.FindTool("ffmpeg");
        var output = Path.Combine(_workDir, "aufnahme.mp4");
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", $"testsrc=duration={seconds}:size=320x240:rate=25",
            "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "25",
            "-c:a", "aac", "-shortest", output,
        })
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)!;
        var err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"Testvideo-Erzeugung fehlgeschlagen: {err}");
        return output;
    }

    /// <summary>
    /// Erzeugt ein Testvideo mit stark schwankender Bitrate: erst Standbild (fast keine
    /// Daten), dann Mandelbrot (viel Bewegung/Detail). Damit unterschätzt die mittlere
    /// Bitrate die zweite Hälfte deutlich – wie bei echten Bildschirmaufnahmen.
    /// </summary>
    private string GenerateVbrTestVideo(int secondsPerHalf)
    {
        var ffmpeg = FfmpegService.FindTool("ffmpeg");
        var output = Path.Combine(_workDir, "aufnahme_vbr.mp4");
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-f", "lavfi", "-i", $"color=black:size=320x240:rate=25:duration={secondsPerHalf}",
            "-f", "lavfi", "-i", "mandelbrot=size=320x240:rate=25",
            "-filter_complex", $"[1:v]trim=duration={secondsPerHalf}[m];[0:v][m]concat=n=2:v=1:a=0[v]",
            "-map", "[v]",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "30", "-g", "5",
            output,
        })
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)!;
        var err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"VBR-Testvideo-Erzeugung fehlgeschlagen: {err}");
        return output;
    }

    [SkippableFact]
    public async Task ProbeAsync_LiefertDauerUndGroesse()
    {
        Skip.IfNot(FfmpegAvailable(), "ffmpeg/ffprobe nicht im PATH");
        var file = GenerateTestVideo(20);

        var info = await _svc.ProbeAsync(file);

        Assert.InRange(info.Duration.TotalSeconds, 19.0, 21.0);
        Assert.Equal(new FileInfo(file).Length, info.SizeBytes);
        Assert.True(info.BytesPerSecond > 0);
    }

    [SkippableFact]
    public async Task SplitAsync_ErzeugtGepolsterteTeileInRichtigerLaenge()
    {
        Skip.IfNot(FfmpegAvailable(), "ffmpeg/ffprobe nicht im PATH");
        var file = GenerateTestVideo(60);
        var info = await _svc.ProbeAsync(file);
        var outDir = Path.Combine(_workDir, "teile");

        var result = await _svc.SplitAsync(file, outDir, segmentSeconds: 10, info.Duration, progress: null, CancellationToken.None);

        // 60 s in 10-s-Stücken → 6 Teile
        Assert.Equal(6, result.Parts.Count);

        // Namen sind nullgepolstert und alphabetisch = chronologisch sortiert
        var namen = result.Parts.Select(Path.GetFileName).ToList();
        Assert.Equal("aufnahme_teil001.mp4", namen[0]);
        Assert.Equal("aufnahme_teil006.mp4", namen[5]);
        Assert.Equal(namen, namen.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));

        // Jeder Teil ist ungefähr 10 s lang (Keyframe-Toleranz)
        foreach (var part in result.Parts)
        {
            var d = (await _svc.ProbeAsync(part)).Duration;
            Assert.InRange(d.TotalSeconds, 8.0, 12.0);
        }
    }

    [SkippableFact]
    public async Task SplitAsync_MeldetFortschrittBisEins()
    {
        Skip.IfNot(FfmpegAvailable(), "ffmpeg/ffprobe nicht im PATH");
        var file = GenerateTestVideo(30);
        var info = await _svc.ProbeAsync(file);
        var outDir = Path.Combine(_workDir, "teile");

        double last = -1;
        var progress = new Progress<double>(p => last = p);
        await _svc.SplitAsync(file, outDir, 10, info.Duration, progress, CancellationToken.None);

        // Progress läuft über den UI-Dispatcher; kurz warten, bis das letzte Ereignis zugestellt ist.
        await Task.Delay(200);
        Assert.Equal(1.0, last, precision: 3);
    }

    [SkippableFact]
    public async Task SplitToMaxSizeAsync_SchneidetBeiBitrateSpitzenNachBisAllesPasst()
    {
        Skip.IfNot(FfmpegAvailable(), "ffmpeg/ffprobe nicht im PATH");
        var file = GenerateVbrTestVideo(secondsPerHalf: 20);
        var info = await _svc.ProbeAsync(file);
        var outDir = Path.Combine(_workDir, "teile");

        // Ziel: rund 4 Teile. Die Mandelbrot-Hälfte liegt weit über der mittleren
        // Bitrate, der erste Anlauf produziert dort also zu große Teile.
        var maxMb = info.SizeBytes / 4.0 / (1024 * 1024);
        var limitBytes = (long)(maxMb * 1024 * 1024);

        var result = await _svc.SplitToMaxSizeAsync(
            file, outDir, maxMb, info, progress: null, attemptStarted: null, CancellationToken.None, maxAttempts: 5);

        Assert.True(result.Attempts >= 2, "Die Nachmess-Schleife hat nicht ausgelöst – Testvideo nicht unausgewogen genug?");
        Assert.Equal(0, result.PartsOverLimit);
        Assert.All(result.Parts, p =>
            Assert.True(new FileInfo(p).Length <= limitBytes,
                $"{Path.GetFileName(p)} ist {new FileInfo(p).Length} Bytes und damit über dem Limit von {limitBytes}."));

        // Vom vorletzten Anlauf duerfen keine Teil-Reste mehr im Zielordner liegen
        Assert.Equal(result.Parts.Count, Directory.GetFiles(outDir).Length);
    }

    [SkippableFact]
    public async Task ApplyChronologicalTimestampsAsync_SetztFortlaufendeDaten()
    {
        Skip.IfNot(FfmpegAvailable(), "ffmpeg/ffprobe nicht im PATH");
        var file = GenerateTestVideo(60);
        var info = await _svc.ProbeAsync(file);
        var outDir = Path.Combine(_workDir, "teile");

        // Festes Originaldatum, damit die erwarteten Teil-Daten deterministisch sind
        var origin = new DateTime(2026, 1, 1, 12, 0, 0);
        File.SetCreationTime(file, origin);

        var result = await _svc.SplitAsync(file, outDir, 10, info.Duration, null, CancellationToken.None);
        await _svc.ApplyChronologicalTimestampsAsync(file, result.Parts, CancellationToken.None);

        // Erster Teil startet exakt am Originaldatum
        Assert.Equal(origin, File.GetCreationTime(result.Parts[0]));

        // Erstelldaten sind streng monoton steigend (chronologisch auch nach Datum sortierbar)
        var daten = result.Parts.Select(File.GetCreationTime).ToList();
        for (int i = 1; i < daten.Count; i++)
            Assert.True(daten[i] > daten[i - 1], $"Teil {i} ist nicht später als Teil {i - 1}");

        // Zweiter Teil startet rund 10 s nach dem Original (Keyframe-Toleranz)
        var abstand = (File.GetCreationTime(result.Parts[1]) - origin).TotalSeconds;
        Assert.InRange(abstand, 8.0, 12.0);
    }

    [SkippableFact]
    public async Task ProbeAsync_WirftBeiUnlesbarerDatei()
    {
        Skip.IfNot(FfmpegAvailable(), "ffmpeg/ffprobe nicht im PATH");
        var bogus = Path.Combine(_workDir, "kaputt.mp4");
        await File.WriteAllTextAsync(bogus, "das ist kein video");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _svc.ProbeAsync(bogus));
    }

    [Fact]
    public void FindTool_WirftMitHinweisWennNichtGefunden()
    {
        var ex = Assert.Throws<FileNotFoundException>(() => FfmpegService.FindTool("gibtsnicht_xyz"));
        Assert.Contains("PATH", ex.Message);
    }
}
