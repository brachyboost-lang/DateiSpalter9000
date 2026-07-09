using DateiSpalter9000.Services;
using Xunit;

namespace DateiSpalter9000.Tests;

/// <summary>Reine Rechen-/Planungslogik – braucht kein ffmpeg.</summary>
public class SplitPlanningTests
{
    // ---- SecondsForTargetSize ----

    [Fact]
    public void SecondsForTargetSize_RechnetGroesseUeberBitrateInDauer()
    {
        // 100 MB bei 1 MB/s → 100 s, minus 5 % Abschlag = 95 s
        var seconds = FfmpegService.SecondsForTargetSize(targetMb: 100, bytesPerSecond: 1024 * 1024);
        Assert.Equal(95.0, seconds, precision: 3);
    }

    [Fact]
    public void SecondsForTargetSize_BeruecksichtigtDenSicherheitsabschlag()
    {
        var mitAbschlag = FfmpegService.SecondsForTargetSize(500, 1_000_000, safetyFactor: 0.90);
        var ohneAbschlag = FfmpegService.SecondsForTargetSize(500, 1_000_000, safetyFactor: 1.0);
        Assert.True(mitAbschlag < ohneAbschlag);
        Assert.Equal(ohneAbschlag * 0.90, mitAbschlag, precision: 6);
    }

    [Fact]
    public void SecondsForTargetSize_ClamptAufMindestensEineSekunde()
    {
        // Winzige Zielgröße bei hoher Bitrate ergäbe < 1 s
        var seconds = FfmpegService.SecondsForTargetSize(targetMb: 0.001, bytesPerSecond: 10_000_000);
        Assert.Equal(1.0, seconds);
    }

    [Theory]
    [InlineData(0, 1_000_000)]
    [InlineData(-5, 1_000_000)]
    [InlineData(100, 0)]
    [InlineData(100, -1)]
    public void SecondsForTargetSize_WirftBeiUngueltigenWerten(double mb, double bps)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FfmpegService.SecondsForTargetSize(mb, bps));
    }

    // ---- NextSafetyFactor ----

    [Fact]
    public void NextSafetyFactor_SkaliertSoDassDerGroessteTeilGepasstHaette()
    {
        // Praxisfall: Teil wurde 291 MB statt 195 MB → Faktor schrumpft um 195/291 plus 2 % Puffer
        var neu = FfmpegService.NextSafetyFactor(0.95, largestPartBytes: 291L * 1024 * 1024, limitBytes: 195L * 1024 * 1024);
        Assert.Equal(0.95 * (195.0 / 291.0) * 0.98, neu, precision: 6);
    }

    [Fact]
    public void NextSafetyFactor_WirdAuchBeiKnapperUeberschreitungKleiner()
    {
        var neu = FfmpegService.NextSafetyFactor(0.95, 196L * 1024 * 1024, 195L * 1024 * 1024);
        Assert.True(neu < 0.95);
    }

    [Fact]
    public void NextSafetyFactor_KlemmtNachUntenAufFuenfProzent()
    {
        var neu = FfmpegService.NextSafetyFactor(0.06, largestPartBytes: 10_000_000_000, limitBytes: 1_000_000);
        Assert.Equal(0.05, neu);
    }

    [Theory]
    [InlineData(0, 100, 100)]
    [InlineData(-1, 100, 100)]
    [InlineData(0.95, 0, 100)]
    [InlineData(0.95, 100, 0)]
    public void NextSafetyFactor_WirftBeiUngueltigenWerten(double faktor, long teilBytes, long limitBytes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FfmpegService.NextSafetyFactor(faktor, teilBytes, limitBytes));
    }

    // ---- ComputePadWidth ----

    [Fact]
    public void ComputePadWidth_MindestensDreiStellen()
    {
        // 60 s / 10 s = 6 Teile → trotzdem 3 Stellen (…_teil001)
        Assert.Equal(3, FfmpegService.ComputePadWidth(TimeSpan.FromSeconds(60), 10));
    }

    [Fact]
    public void ComputePadWidth_WaechstMitVielenTeilen()
    {
        // 20000 s / 1 s = 20000 Teile → 5 Stellen
        Assert.Equal(5, FfmpegService.ComputePadWidth(TimeSpan.FromSeconds(20_000), 1));
    }

    [Fact]
    public void ComputePadWidth_RundetTeilanzahlAuf()
    {
        // 25 s / 10 s = 2,5 → aufgerundet 3 Teile, weiterhin 3 Stellen
        Assert.Equal(3, FfmpegService.ComputePadWidth(TimeSpan.FromSeconds(25), 10));
    }

    [Fact]
    public void ComputePadWidth_GepolsterteNamenSortierenChronologisch()
    {
        // Ohne Polsterung sortiert "teil10" vor "teil2"; mit fester Breite nicht mehr.
        int pad = FfmpegService.ComputePadWidth(TimeSpan.FromSeconds(1200), 60); // 20 Teile → 3 Stellen
        var namen = Enumerable.Range(1, 20)
            .Select(i => $"teil{i.ToString().PadLeft(pad, '0')}")
            .ToList();
        var sortiert = namen.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(namen, sortiert);
    }

    [Fact]
    public void ComputePadWidth_WirftBeiNichtPositiverSegmentdauer()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FfmpegService.ComputePadWidth(TimeSpan.FromSeconds(60), 0));
    }

    // ---- MediaInfo.BytesPerSecond ----

    [Fact]
    public void MediaInfo_BytesPerSecond_TeiltGroesseDurchDauer()
    {
        var info = new MediaInfo(TimeSpan.FromSeconds(10), SizeBytes: 2_000_000);
        Assert.Equal(200_000, info.BytesPerSecond);
    }

    [Fact]
    public void MediaInfo_BytesPerSecond_IstNullBeiDauerNull()
    {
        var info = new MediaInfo(TimeSpan.Zero, SizeBytes: 1_000_000);
        Assert.Equal(0, info.BytesPerSecond);
    }
}
