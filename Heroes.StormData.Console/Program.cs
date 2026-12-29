using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Heroes.LocaleText;
using Heroes.StormData;
using Heroes.StormData.CASC;
using TACTLib.Client;

Stopwatch totalStopwatch = Stopwatch.StartNew();

CASCStorageConfig config = HeroesLoader.GetOnlineCASCConfig(isPtr: false);
//CASCStorageConfig config = HeroesLoader.GetCASCConfig("");

// TACTLib's log is written only to this file (not the console), from when the storage is opened until it is disposed
string tactLogFilePath = Path.Combine(Environment.CurrentDirectory, "tactlib.log");
config.LogFilePath = tactLogFilePath;

Console.WriteLine($"Writing the TACTLib log to {tactLogFilePath}");

// the files downloaded from the CDN are kept here and read from here the next time (an online storage, or a local one with DownloadMissingLocalFiles)
string cdnCacheDirectory = Path.Combine(Environment.CurrentDirectory, "cdncache");
config.CacheDirectory = cdnCacheDirectory;

Console.WriteLine($"Using the CDN cache in {cdnCacheDirectory} ({FormatCacheSize(cdnCacheDirectory)})");

using HttpClient httpClient = new();

using CASCStorage? cascStorage = await OpenCASCStorageAsync();

if (cascStorage is null)
    return 1;

HeroesLoader heroesLoader = RunStep("Loading the HeroesLoader", () => HeroesLoader.LoadWithCASC(cascStorage));

RunAction("Loading the stormmods", () => heroesLoader.LoadStormMods());

var stormCatalog = heroesLoader.StormCatalog;

var abilLinkIds = RunStep("Getting the ability link ids", () => stormCatalog.GetAbilLinkIds());

Console.WriteLine($"Found {abilLinkIds.Count} ability links.");

// the indexes start at 0 (the list position); an index with no id (the default element of an ability class) is skipped
string abilLinkIdsFilePath = Path.Combine(Environment.CurrentDirectory, "abilLinkIds.json");

RunAction("Writing the ability link ids", () =>
{
    using FileStream fileStream = File.Create(abilLinkIdsFilePath);
    using Utf8JsonWriter writer = new(fileStream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    writer.WriteStartObject();

    for (int i = 0; i < abilLinkIds.Count; i++)
    {
        if (abilLinkIds[i].Length > 0)
            writer.WriteString(i.ToString(), abilLinkIds[i]);
    }

    writer.WriteEndObject();
});

Console.WriteLine($"Wrote the ability link ids to {abilLinkIdsFilePath}");

// a gamestring that every locale has, to show the locale changes
const string sampleGameStringId = "Unit/Name/HeroAbathur";

RunAction($"Loading the {StormLocale.ENUS} gamestrings", () => heroesLoader.LoadGameStrings(StormLocale.ENUS));
WriteGameStringsInfo();

IReadOnlyList<string> mapTitles = RunStep("Getting the map titles", () => heroesLoader.GetMapTitles());
Console.WriteLine($"Found {mapTitles.Count} maps.");

string[] mapTitlesToLoad = ["Alterac Pass", "Braxis Holdout", "Cursed Hollow", "Volskaya Foundry"];

foreach (string mapTitle in mapTitlesToLoad)
{
    // the loaded gamestrings are reloaded to include the map's gamestrings
    bool isMapLoaded = RunStep($"Loading the map {mapTitle}", () => heroesLoader.TryLoadMapMod(mapTitle));

    if (!isMapLoaded)
    {
        Console.WriteLine($"  The map {mapTitle} was not found.");
        continue;
    }

    StormMap stormMap = heroesLoader.GetStormMap(mapTitle);

    IReadOnlyList<StormMapDependency> dependencies = heroesLoader.GetLoadedStormMapDependencies();
    Console.WriteLine($"  {dependencies.Count} stormmods: {string.Join(", ", dependencies.Select(x => x.Name))}");

    WriteGameStringsInfo();
}

// the last map stays loaded, so its gamestrings are loaded for each locale too
StormLocale[] localesToLoad = [StormLocale.DEDE, StormLocale.KOKR, StormLocale.ZHCN, StormLocale.ENUS];

foreach (StormLocale locale in localesToLoad)
{
    RunAction($"Loading the {locale} gamestrings", () => heroesLoader.LoadGameStrings(locale));
    WriteGameStringsInfo();
}

RunStep($"Unloading the map {heroesLoader.LoadedMapTitle}", heroesLoader.UnloadMapMod);
WriteGameStringsInfo();

Console.WriteLine($"The CDN cache in {cdnCacheDirectory} now has {FormatCacheSize(cdnCacheDirectory)}.");
Console.WriteLine($"Finished in {FormatElapsed(totalStopwatch.Elapsed)}. The TACTLib log is in {tactLogFilePath}");

return 0;

// only opening the storage is asynchronous, so Ctrl+C cancels only that; afterwards it ends the process as usual
// returns null if it was canceled
async Task<CASCStorage?> OpenCASCStorageAsync()
{
    using CancellationTokenSource cancellationTokenSource = new();

    void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        cancellationTokenSource.Cancel();
    }

    ConsoleProgress cascProgress = new();
    Console.CancelKeyPress += OnCancelKeyPress;

    try
    {
        return await RunStepAsync("Opening the CASC storage", () => HeroesLoader.OpenCASCStorageAsync(config, httpClient, cascProgress, cancellationTokenSource.Token));
    }
    catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
    {
        cascProgress.EndLine();
        Console.WriteLine("Canceled opening the CASC storage.");

        return null;
    }
    finally
    {
        Console.CancelKeyPress -= OnCancelKeyPress;
        cascProgress.EndLine();
    }
}

void WriteGameStringsInfo()
{
    string sampleGameString = stormCatalog.TryGetGameString(sampleGameStringId, out string? gameString) ? gameString : "(not found)";

    Console.WriteLine($"  Map: {heroesLoader.LoadedMapTitle ?? "(none)"}, locale: {heroesLoader.GameStringsLocale?.ToString() ?? "(none)"}, " +
        $"{stormCatalog.GetGameStrings().Count} gamestrings, {sampleGameStringId}: {sampleGameString}");
}

static T RunStep<T>(string name, Func<T> step)
{
    Console.WriteLine($"{name}...");

    Stopwatch stopwatch = Stopwatch.StartNew();
    T result = step();

    Console.WriteLine($"{name} done ({FormatElapsed(stopwatch.Elapsed)}).");

    return result;
}

static async Task<T> RunStepAsync<T>(string name, Func<Task<T>> step)
{
    Console.WriteLine($"{name}...");

    Stopwatch stopwatch = Stopwatch.StartNew();
    T result = await step();

    Console.WriteLine($"{name} done ({FormatElapsed(stopwatch.Elapsed)}).");

    return result;
}

static void RunAction(string name, Action step) => RunStep<object?>(name, () =>
{
    step();
    return null;
});

// the .tmp files are downloads that were not moved into place yet, which are never read
static string FormatCacheSize(string cacheDirectory)
{
    if (!Directory.Exists(cacheDirectory))
        return "empty";

    long fileCount = 0;
    long totalBytes = 0;

    foreach (FileInfo file in new DirectoryInfo(cacheDirectory).EnumerateFiles("*", SearchOption.AllDirectories))
    {
        if (file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
            continue;

        fileCount++;
        totalBytes += file.Length;
    }

    return $"{fileCount} files, {totalBytes / (1024.0 * 1024.0):0.0} MB";
}

static string FormatElapsed(TimeSpan elapsed) => elapsed.TotalSeconds < 60 ? $"{elapsed.TotalSeconds:0.00}s" : $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s";

/// <summary>
/// Writes the progress of opening a CASC storage to the console, one line per <see cref="ProgressStage"/>.
/// The line of the current stage is rewritten in place as its percentage goes up; when the output is redirected, only the start and end of each stage are written.
/// </summary>
/// <remarks>
/// It writes each report when it is made, rather than posting it to the thread pool like <see cref="Progress{T}"/>, so the lines are written in order.
/// TACTLib makes the reports one at a time, even the ones it makes from thread pool threads.
/// </remarks>
internal sealed class ConsoleProgress : IProgress<ProgressInfo>
{
    private readonly bool _isOutputRedirected = Console.IsOutputRedirected;
    private readonly Stopwatch _stageStopwatch = new();

    private ProgressStage? _currentStage;
    private bool _isLineOpen;

    public void Report(ProgressInfo value)
    {
        if (_currentStage != value.Stage)
        {
            EndLine();

            _currentStage = value.Stage;
            _stageStopwatch.Restart();

            if (_isOutputRedirected)
                Console.WriteLine($"  [{value.Stage}] {value.Message}");
        }

        if (_isOutputRedirected)
        {
            if (value.Percentage >= 100)
                Console.WriteLine($"  [{value.Stage}] done ({_stageStopwatch.Elapsed.TotalSeconds:0.00}s)");

            return;
        }

        Console.Write($"\r  [{value.Stage}] {value.Message} {value.Percentage,3}%");
        _isLineOpen = true;

        if (value.Percentage >= 100)
        {
            Console.Write($" ({_stageStopwatch.Elapsed.TotalSeconds:0.00}s)");
            EndLine();
        }
    }

    /// <summary>
    /// Ends the line of the current stage, if it is still open, e.g. when a stage stops before it reaches 100%.
    /// </summary>
    public void EndLine()
    {
        if (!_isLineOpen)
            return;

        Console.WriteLine();
        _isLineOpen = false;
    }
}
