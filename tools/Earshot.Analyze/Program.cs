using System.Globalization;
using Earshot.Core.Analysis;
using Earshot.Core.Ducking;
using Earshot.Core.Settings;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

// Earshot.Analyze: runs the detection and ducking pipeline over a recording of game audio and
// reports what Earshot would have done. Record a clip from the app ("Record game audio"),
// then iterate on detection without having to replay the game.

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine("""
        Usage: Earshot.Analyze <audio file> [options]

          --preset <id>         Preset to use (competitive, battle-royale, balanced, story, ...). Default: balanced
          --sensitivity <0-1>   Personal sensitivity. Default: 0.5
          --music-db <dBFS>     Assumed music level for masking. Default: -14
          --csv <path>          Write a 15 ms timeline (time, game peak, duck dB) as CSV
          --quiet               Only print the summary
        """);
    return 0;
}

string path = args[0];
string presetId = Option("--preset") ?? BuiltInPresets.BalancedId;
double sensitivity = double.Parse(Option("--sensitivity") ?? "0.5");
double musicDb = double.Parse(Option("--music-db") ?? "-14");
string? csvPath = Option("--csv");
bool quiet = args.Contains("--quiet");

var settings = new AppSettings();
var profile = settings.Presets.FirstOrDefault(p => p.Id.Equals(presetId, StringComparison.OrdinalIgnoreCase));
if (profile is null)
{
    Console.Error.WriteLine($"Unknown preset '{presetId}'. Known: {string.Join(", ", settings.Presets.Select(p => p.Id))}");
    return 1;
}

using var reader = new AudioFileReader(path);
ISampleProvider source = reader;
if (source.WaveFormat.SampleRate != 48000)
    source = new WdlResamplingSampleProvider(source, 48000);
int channels = source.WaveFormat.Channels;

var analyzer = new CueAnalyzer(48000)
{
    Sensitivity = Math.Clamp(sensitivity + profile.SensitivityOffset, 0, 1),
};
var envelope = new DuckingEnvelope();
envelope.Configure(profile.Ducking);

var counts = new Dictionary<CueCategory, int>();
var timeline = new List<(double Time, float Peak, double Duck)>();
const double tick = 0.015;
double nextTick = 0;
double duckedSeconds = 0, duckSum = 0, maxDuck = 0;

analyzer.CueDetected += cue =>
{
    double importance = ImportanceModel.Evaluate(cue, profile.Weights, musicDb);
    double depth = profile.Ducking.MaxDuckDb * importance;
    envelope.Request(depth, ImportanceModel.HoldScale(cue.Category), cue.TimeSeconds);
    counts[cue.Category] = counts.GetValueOrDefault(cue.Category) + 1;
    if (!quiet)
        Console.WriteLine($"{FormatTime(cue.TimeSeconds)}  {cue.Category,-8}  conf {cue.Confidence:F2}  " +
                          $"peak {cue.PeakDb,6:F1} dB  snr {cue.SnrDb,5:F1} dB  -> importance {importance:F2}, duck {depth,4:F1} dB");
};

Console.WriteLine($"Analyzing {Path.GetFileName(path)} with preset '{profile.Name}', sensitivity {analyzer.Sensitivity:F2}, music at {musicDb} dBFS");
Console.WriteLine();

var buffer = new float[4800 * channels];
int read;
while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
{
    analyzer.Process(buffer.AsSpan(0, read), channels);

    // Advance the envelope in stream time.
    while (nextTick <= analyzer.TimeSeconds)
    {
        double duck = envelope.Tick(nextTick, tick);
        if (duck > 0.5) duckedSeconds += tick;
        duckSum += duck * tick;
        maxDuck = Math.Max(maxDuck, duck);
        if (csvPath is not null) timeline.Add((nextTick, analyzer.LastFrame.PeakDb, duck));
        nextTick += tick;
    }
}

double total = Math.Max(analyzer.TimeSeconds, 1e-9);
Console.WriteLine();
Console.WriteLine($"Duration        {FormatTime(total)}");
Console.WriteLine($"Cues            {string.Join(", ", counts.OrderBy(k => k.Key).Select(k => $"{k.Key}: {k.Value}"))}");
Console.WriteLine($"Time ducked     {duckedSeconds / total:P0}");
Console.WriteLine($"Average duck    {duckSum / total:F1} dB (max {maxDuck:F1} dB)");

if (csvPath is not null)
{
    using var writer = new StreamWriter(csvPath);
    writer.WriteLine("time,game_peak_db,duck_db");
    foreach (var (time, peak, duck) in timeline)
        writer.WriteLine($"{time:F3},{peak:F1},{duck:F2}");
    Console.WriteLine($"Timeline        {csvPath}");
}

return 0;

string? Option(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static string FormatTime(double seconds) => TimeSpan.FromSeconds(seconds).ToString(@"mm\:ss\.fff");
