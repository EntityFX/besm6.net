using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Session.Jobs;
using Besm6.Session.Launch;
using Besm6.Session.Resources;

namespace Besm6.Android.Services;

/// <summary>Progress of an app-private resource import or session copy operation.</summary>
public sealed record AndroidCopyProgress(
    string Stage,
    string FileName,
    long BytesCopied,
    long TotalBytes,
    int FileIndex,
    int FileCount)
{
    public double Fraction => TotalBytes <= 0
        ? 0
        : Math.Clamp((double)BytesCopied / TotalBytes, 0, 1);
}

/// <summary>One input file for the Android resource importer.</summary>
public sealed record AndroidImportSource(
    string FileName,
    long? Length,
    Func<CancellationToken, Task<Stream>> OpenAsync)
{
    public static AndroidImportSource FromPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        long length = File.Exists(path) ? new FileInfo(path).Length : 0;
        return new AndroidImportSource(Path.GetFileName(path), length, _ =>
            Task.FromResult<Stream>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                81_920, FileOptions.Asynchronous | FileOptions.SequentialScan)));
    }
}

/// <summary>Result of copying user-selected files into app-private storage.</summary>
public sealed record AndroidImportResult(IReadOnlyList<string> Files, long TotalBytes);

/// <summary>Result of importing a custom machine JSON configuration.</summary>
public sealed record AndroidMachineJsonImportResult(
    string Path,
    LaunchScenario Scenario,
    IReadOnlyList<string> ReferencedFiles);

/// <summary>Structured error of OS resource preparation (missing images, invalid configuration).</summary>
public sealed class AndroidOsResourceException : Exception
{
    public AndroidOsResourceException(string message) : base(message)
    {
    }

    public AndroidOsResourceException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// Android app-private OS resource layout: imported pristine images, imported machine JSON files and
/// per-session working copies. Images are never bundled in the repository/APK and are never modified.
/// </summary>
public static class AndroidOsResources
{
    private const int CopyBufferSize = 81_920;
    private const long FreeSpaceGuardBytes = 16L * 1024 * 1024;

    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    /// <summary>True for scenarios that require a real guest OS session.</summary>
    public static bool IsOsScenario(LaunchScenario scenario) =>
        scenario is LaunchScenario.OsDubna or LaunchScenario.OsDispak;

    /// <summary>Family folder name for app-private OS resources.</summary>
    public static string FamilyFolder(LaunchScenario scenario) => scenario switch
    {
        LaunchScenario.OsDubna => "dubna",
        LaunchScenario.OsDispak => "dispak",
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), "Only OS Dubna and DISPAK have image sets."),
    };

    public static string ImagesDirectory(string appRoot, LaunchScenario scenario) =>
        Path.Combine(appRoot, "os-images", FamilyFolder(scenario));

    public static string MachinesDirectory(string appRoot) => Path.Combine(appRoot, "machines");

    /// <summary>Baseline image names required by the built-in Dubna/DISPAK machine configuration.</summary>
    public static IReadOnlyList<string> BuiltInRequiredFiles(LaunchScenario scenario)
    {
        if (!IsOsScenario(scenario)) return [];
        MachineJobConfiguration configuration = AndroidOsMachineConfigStager.BuildBuiltInConfiguration(
            scenario, ExecutionSpeed.Max, MachineExecutionModel.Functional);
        return CollectReferencedFiles(configuration);
    }

    /// <summary>
    /// Files required for a scenario, either from the built-in template or from the imported machine JSON.
    /// Only basenames are returned because the Android importer never consumes arbitrary host paths.
    /// </summary>
    public static IReadOnlyList<string> RequiredFiles(LaunchScenario scenario, string? machineJsonPath = null)
    {
        if (!IsOsScenario(scenario)) return [];
        if (string.IsNullOrWhiteSpace(machineJsonPath)) return BuiltInRequiredFiles(scenario);
        if (!File.Exists(machineJsonPath))
            throw new AndroidOsResourceException("Импортированный машинный JSON не найден: " +
                Path.GetFileName(machineJsonPath));
        MachineJobConfiguration configuration;
        try
        {
            configuration = MachineJobConfiguration.Load(machineJsonPath);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or ArgumentException or InvalidDataException)
        {
            throw new AndroidOsResourceException("Машинный JSON не читается: " + ex.Message, ex);
        }
        ValidateNativeOsConfiguration(configuration, scenario);
        return CollectReferencedFiles(configuration);
    }

    public static IReadOnlyList<string> MissingFiles(LaunchScenario scenario, string imageDirectory,
        string? machineJsonPath = null)
    {
        if (!IsOsScenario(scenario)) return [];
        IReadOnlyList<string> required = RequiredFiles(scenario, machineJsonPath);
        return required
            .Where(name => !File.Exists(Path.Combine(imageDirectory, name)))
            .ToArray();
    }

    public static string FormatMissingFilesMessage(LaunchScenario scenario, string imageDirectory,
        IReadOnlyList<string> missing)
    {
        ArgumentNullException.ThrowIfNull(missing);
        string family = scenario == LaunchScenario.OsDubna ? "ОС Дубна" : "ОС Диспак";
        return $"Не найдены образы {family}: {string.Join(", ", missing)}. " +
               $"Импортируйте файлы образов в «{imageDirectory}» (кнопка «Импортировать образы»). " +
               "Встроенная hosted-подмена для сценариев ОС не используется.";
    }

    /// <summary>Copies selected files atomically into the app-private image directory.</summary>
    public static async Task<AndroidImportResult> ImportFilesAsync(
        string destinationDirectory,
        IReadOnlyList<AndroidImportSource> files,
        IProgress<AndroidCopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ArgumentNullException.ThrowIfNull(files);
        Directory.CreateDirectory(destinationDirectory);
        long totalBytes = files.Sum(file => Math.Max(0, file.Length ?? 0));
        EnsureFreeSpace(destinationDirectory, totalBytes);
        var installed = new List<string>(files.Count);
        long completedBytes = 0;
        for (int index = 0; index < files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AndroidImportSource file = files[index];
            string fileName = ValidateFileName(file.FileName);
            string destination = Path.Combine(destinationDirectory, fileName);
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            long fileBase = completedBytes;
            long copied = 0;
            try
            {
                await using Stream source = await file.OpenAsync(cancellationToken).ConfigureAwait(false);
                await using var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                byte[] buffer = new byte[CopyBufferSize];
                progress?.Report(new AndroidCopyProgress("import", fileName, fileBase, totalBytes, index, files.Count));
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = await source.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    copied += read;
                    completedBytes += read;
                    progress?.Report(new AndroidCopyProgress("import", fileName, fileBase + copied,
                        totalBytes > 0 ? totalBytes : fileBase + copied, index, files.Count));
                }
                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                target.Close();
                cancellationToken.ThrowIfCancellationRequested();
                if (file.Length is { } declared && declared >= 0 && copied != declared)
                    throw new AndroidOsResourceException(
                        $"Файл «{fileName}» изменился во время импорта (ожидалось {declared} байт, скопировано {copied}).");
                File.Move(temp, destination, overwrite: true);
                installed.Add(fileName);
            }
            catch (OperationCanceledException)
            {
                TryDelete(temp);
                throw;
            }
            catch (AndroidOsResourceException)
            {
                TryDelete(temp);
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(temp);
                throw new AndroidOsResourceException(
                    $"Не удалось импортировать «{fileName}»: {ex.Message}", ex);
            }
        }
        progress?.Report(new AndroidCopyProgress("import", installed.LastOrDefault() ?? "",
            completedBytes, Math.Max(completedBytes, totalBytes), Math.Max(0, files.Count - 1), files.Count));
        return new AndroidImportResult(installed, completedBytes);
    }

    /// <summary>
    /// Imports a custom OS machine JSON into app-private storage. Embedded job queues and preattached
    /// card decks are rejected so the application queue remains the single queue for the session.
    /// </summary>
    public static async Task<AndroidMachineJsonImportResult> ImportMachineJsonAsync(
        string machinesDirectory,
        string json,
        IProgress<AndroidCopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machinesDirectory);
        ArgumentNullException.ThrowIfNull(json);
        if (string.IsNullOrWhiteSpace(json))
            throw new AndroidOsResourceException("Машинный JSON пуст.");
        Directory.CreateDirectory(machinesDirectory);
        byte[] bytes = new UTF8Encoding(false).GetBytes(json);
        string temp = Path.Combine(machinesDirectory, "import-" + Guid.NewGuid().ToString("N") + ".json.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            MachineJobConfiguration configuration;
            try
            {
                configuration = MachineJobConfiguration.Load(temp);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                           or ArgumentException or InvalidDataException)
            {
                throw new AndroidOsResourceException("Машинный JSON не читается: " + ex.Message, ex);
            }
            LaunchScenario scenario = ResolveScenario(configuration);
            ValidateNativeOsConfiguration(configuration, scenario);
            string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..16];
            string finalPath = Path.Combine(machinesDirectory,
                $"{configuration.NativeOs!.ToLowerInvariant()}-{hash}.json");
            File.Move(temp, finalPath, overwrite: true);
            progress?.Report(new AndroidCopyProgress("machine-json", Path.GetFileName(finalPath),
                bytes.Length, bytes.Length, 0, 1));
            return new AndroidMachineJsonImportResult(finalPath, scenario, CollectReferencedFiles(configuration));
        }
        catch (OperationCanceledException)
        {
            TryDelete(temp);
            throw;
        }
        catch (AndroidOsResourceException)
        {
            TryDelete(temp);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            throw new AndroidOsResourceException("Не удалось импортировать машинный JSON: " + ex.Message, ex);
        }
    }

    /// <summary>Validates that a machine configuration belongs to the expected OS scenario.</summary>
    public static LaunchScenario ResolveScenario(MachineJobConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        string? nativeOs = configuration.NativeOs?.Trim().ToLowerInvariant();
        return nativeOs switch
        {
            "dubna" => LaunchScenario.OsDubna,
            "dispak" => LaunchScenario.OsDispak,
            _ => throw new AndroidOsResourceException(
                "Машинный JSON должен задавать nativeOs \"dubna\" или \"dispak\"."),
        };
    }

    public static void ValidateNativeOsConfiguration(MachineJobConfiguration configuration, LaunchScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        LaunchScenario actual = ResolveScenario(configuration);
        if (actual != scenario)
        {
            string expected = scenario == LaunchScenario.OsDubna ? "ОС Дубна" : "ОС Диспак";
            throw new AndroidOsResourceException(
                $"Машинный JSON относится к «{actual}» и не подходит для сценария «{expected}».");
        }
        if (configuration.Jobs is { Count: > 0 })
            throw new AndroidOsResourceException(
                "Машинный JSON содержит встроенную очередь jobs; удалите её и добавляйте .dub через очередь приложения.");
        if (configuration.Devices?.PaperTapes is { Count: > 0 })
            throw new AndroidOsResourceException(
                "Машинный JSON содержит встроенные paperTapes; добавляйте задания через очередь приложения.");
        if (configuration.Devices?.Media is { } media &&
            media.Any(entry => string.Equals(entry.Kind, "card", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(entry.Kind, "vu", StringComparison.OrdinalIgnoreCase)))
            throw new AndroidOsResourceException(
                "Машинный JSON содержит встроенную карточную колоду (media kind card/vu); " +
                "удалите её и добавляйте .dub через очередь приложения.");
        if (configuration.Devices?.Media is { } attachments &&
            attachments.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Role)))
            throw new AndroidOsResourceException("Машинный JSON содержит некорректное описание media без role.");
        if (configuration.NativeOs is not null &&
            string.Equals(configuration.NativeOs.Trim(), "dispak", StringComparison.OrdinalIgnoreCase) &&
            (configuration.BootImage is null || string.IsNullOrWhiteSpace(configuration.BootImage.File) ||
             string.IsNullOrWhiteSpace(configuration.ReadyMarker)))
            throw new AndroidOsResourceException(
                "Конфигурация Диспака требует bootImage.file и readyMarker.");
    }

    private static IReadOnlyList<string> CollectReferencedFiles(MachineJobConfiguration configuration)
    {
        var files = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (configuration.BootImage is { File: { Length: > 0 } boot })
            files.Add(Path.GetFileName(boot));
        foreach (MachineMediaAttachment media in configuration.Devices?.Media ?? [])
        {
            if (media is null || string.IsNullOrWhiteSpace(media.File)) continue;
            if (string.Equals(media.Kind, "card", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(media.Kind, "vu", StringComparison.OrdinalIgnoreCase)) continue;
            files.Add(Path.GetFileName(media.File));
        }
        return files.ToArray();
    }

    private static string ValidateFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new AndroidOsResourceException("Имя файла ресурса пустое.");
        string trimmed = name.Trim();
        if (!string.Equals(trimmed, Path.GetFileName(trimmed), StringComparison.Ordinal) ||
            trimmed is "." or "..")
            throw new AndroidOsResourceException("Недопустимое имя файла ресурса: " + name);
        return trimmed;
    }

    private static void EnsureFreeSpace(string destinationDirectory, long totalBytes)
    {
        if (totalBytes <= 0) return;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(destinationDirectory));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;
            long required = totalBytes + FreeSpaceGuardBytes;
            if (drive.AvailableFreeSpace < required)
                throw new AndroidOsResourceException(
                    $"Недостаточно свободного места для импорта: нужно {FormatMegabytes(required)}, " +
                    $"доступно {FormatMegabytes(drive.AvailableFreeSpace)}.");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException
                                       or NotSupportedException)
        {
            // Free-space probing is advisory on platforms where DriveInfo is unavailable.
        }
    }

    internal static string FormatMegabytes(long bytes) =>
        (bytes / (1024.0 * 1024.0)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " МБ";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temporary file that could not be removed must not mask the original error.
        }
    }

    internal static JsonSerializerOptions SerializerOptions => ConfigJsonOptions;

    internal static string SerializeConfiguration(MachineJobConfiguration configuration)
    {
        JsonNode? node = JsonSerializer.SerializeToNode(configuration, ConfigJsonOptions);
        if (node is JsonObject obj)
        {
            string? computedKey = obj.Select(pair => pair.Key)
                .FirstOrDefault(key => string.Equals(key, "assetDirectory", StringComparison.OrdinalIgnoreCase));
            if (computedKey is not null) obj.Remove(computedKey);
        }
        return node?.ToJsonString(ConfigJsonOptions) ??
               throw new AndroidOsResourceException("Не удалось сформировать машинный JSON сеанса.");
    }
}

/// <summary>Description of one staging operation (built-in or imported OS configuration).</summary>
public sealed record AndroidOsStagingRequest(
    LaunchScenario Scenario,
    string ImageDirectory,
    string? MachineJsonPath,
    ExecutionSpeed Speed,
    MachineExecutionModel ExecutionModel,
    long MaxImageBytes);

/// <summary>Result of staging a session machine configuration and its working copies.</summary>
public sealed record AndroidOsStagingResult(
    string ConfigurationPath,
    MachineJobConfiguration Configuration,
    IReadOnlyList<StagedResource> StagedMedia);

/// <summary>
/// Builds the per-session machine configuration inside a staging workspace. Every unique source image
/// is copied once (alias roles share one backing copy); the generated machine JSON refers only to the
/// staged working copies, so pristine imported images stay untouched.
/// </summary>
public static class AndroidOsMachineConfigStager
{
    public static async Task<AndroidOsStagingResult> StageAsync(
        AndroidOsStagingRequest request,
        string sessionDirectory,
        SessionResourceWorkspace mediaWorkspace,
        IProgress<AndroidCopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionDirectory);
        ArgumentNullException.ThrowIfNull(mediaWorkspace);
        if (!AndroidOsResources.IsOsScenario(request.Scenario))
            throw new ArgumentOutOfRangeException(nameof(request), "Staging is defined only for OS scenarios.");
        if (!Directory.Exists(request.ImageDirectory))
            throw new AndroidOsResourceException(
                "Каталог образов ОС не найден: " + request.ImageDirectory +
                ". Импортируйте образы перед запуском ОС.");

        MachineJobConfiguration configuration = LoadBaseConfiguration(request);
        IReadOnlyList<string> required = AndroidOsResources.RequiredFiles(request.Scenario,
            request.MachineJsonPath);
        string[] missing = required
            .Where(name => !File.Exists(Path.Combine(request.ImageDirectory, name)))
            .ToArray();
        if (missing.Length != 0)
            throw new AndroidOsResourceException(
                AndroidOsResources.FormatMissingFilesMessage(request.Scenario, request.ImageDirectory, missing));

        var sourceFiles = new List<string>();
        if (configuration.BootImage is { File: { Length: > 0 } boot })
            sourceFiles.Add(Path.GetFileName(boot));
        foreach (MachineMediaAttachment media in configuration.Devices?.Media ?? [])
        {
            if (media is null || string.IsNullOrWhiteSpace(media.File)) continue;
            string name = Path.GetFileName(media.File);
            if (!sourceFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) sourceFiles.Add(name);
        }

        var lengths = sourceFiles.ToDictionary(name =>
            name, name => new FileInfo(Path.Combine(request.ImageDirectory, name)).Length,
            StringComparer.OrdinalIgnoreCase);
        long totalBytes = lengths.Values.Sum();
        long completedBytes = 0;
        var stagedBySource = new Dictionary<string, StagedResource>(StringComparer.OrdinalIgnoreCase);
        var stagedEntries = new List<StagedResource>();

        async Task<StagedResource> StageFileAsync(string fileName, int index)
        {
            if (stagedBySource.TryGetValue(fileName, out StagedResource? existing)) return existing;
            cancellationToken.ThrowIfCancellationRequested();
            string sourcePath = Path.Combine(request.ImageDirectory, fileName);
            long fileBase = completedBytes;
            long fileLength = lengths[fileName];
            IProgress<ResourceCopyProgress>? innerProgress = progress is null
                ? null
                : new InlineProgress<ResourceCopyProgress>(sample => progress.Report(new AndroidCopyProgress(
                    "stage",
                    fileName,
                    fileBase + sample.BytesCopied,
                    totalBytes,
                    index,
                    sourceFiles.Count)));
            StagedResource staged = await mediaWorkspace.StageAsync(sourcePath,
                request.MaxImageBytes, innerProgress, cancellationToken).ConfigureAwait(false);
            if (staged.Reused)
            {
                progress?.Report(new AndroidCopyProgress("stage", fileName, fileBase + staged.Length,
                    totalBytes, index, sourceFiles.Count));
            }
            completedBytes = Math.Max(completedBytes, fileBase + fileLength);
            stagedBySource[fileName] = staged;
            stagedEntries.Add(staged);
            return staged;
        }

        string? VerifySha(string? declared, StagedResource staged, string fileName)
        {
            if (string.IsNullOrWhiteSpace(declared)) return null;
            if (declared.Length != 64 || !declared.All(Uri.IsHexDigit))
                throw new AndroidOsResourceException(
                    $"Машинный JSON содержит некорректную SHA256 для файла «{fileName}».");
            if (!string.Equals(declared, staged.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new AndroidOsResourceException($"SHA256 файла «{fileName}» не совпадает с указанной в JSON.");
            return staged.Sha256;
        }

        if (configuration.BootImage is { } bootImage && !string.IsNullOrWhiteSpace(bootImage.File))
        {
            string name = Path.GetFileName(bootImage.File);
            int index = Math.Max(0, sourceFiles.FindIndex(entry =>
                string.Equals(entry, name, StringComparison.OrdinalIgnoreCase)));
            StagedResource staged = await StageFileAsync(name, index).ConfigureAwait(false);
            VerifySha(bootImage.Sha256, staged, name);
            bootImage.File = "media/" + staged.Name;
        }

        if (configuration.Devices?.Media is { } mediaList)
        {
            foreach (MachineMediaAttachment media in mediaList)
            {
                if (media is null || string.IsNullOrWhiteSpace(media.File)) continue;
                string name = Path.GetFileName(media.File);
                int index = Math.Max(0, sourceFiles.FindIndex(entry =>
                    string.Equals(entry, name, StringComparison.OrdinalIgnoreCase)));
                StagedResource staged = await StageFileAsync(name, index).ConfigureAwait(false);
                VerifySha(media.Sha256, staged, name);
                media.File = "media/" + staged.Name;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        string configurationPath = Path.Combine(sessionDirectory, "machine.json");
        string json = AndroidOsResources.SerializeConfiguration(configuration);
        await File.WriteAllTextAsync(configurationPath, json, new UTF8Encoding(false), cancellationToken)
            .ConfigureAwait(false);
        MachineJobConfiguration reloaded = MachineJobConfiguration.Load(configurationPath);
        return new AndroidOsStagingResult(configurationPath, reloaded,
            Array.AsReadOnly(stagedEntries.ToArray()));
    }

    private static MachineJobConfiguration LoadBaseConfiguration(AndroidOsStagingRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.MachineJsonPath))
            return BuildBuiltInConfiguration(request.Scenario, request.Speed, request.ExecutionModel);
        if (!File.Exists(request.MachineJsonPath))
            throw new AndroidOsResourceException(
                "Импортированный машинный JSON не найден: " + Path.GetFileName(request.MachineJsonPath));
        MachineJobConfiguration configuration;
        try
        {
            configuration = MachineJobConfiguration.Load(request.MachineJsonPath);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
                                       or ArgumentException or InvalidDataException)
        {
            throw new AndroidOsResourceException("Машинный JSON не читается: " + ex.Message, ex);
        }
        AndroidOsResources.ValidateNativeOsConfiguration(configuration, request.Scenario);
        return configuration;
    }

    /// <summary>Built-in machine configuration matching the verified Dubna/DISPAK media role layout.</summary>
    public static MachineJobConfiguration BuildBuiltInConfiguration(
        LaunchScenario scenario,
        ExecutionSpeed speed,
        MachineExecutionModel executionModel)
    {
        if (!AndroidOsResources.IsOsScenario(scenario))
            throw new ArgumentOutOfRangeException(nameof(scenario), "Built-in configuration exists only for OS scenarios.");
        string speedName = speed switch
        {
            ExecutionSpeed.Original => "original",
            ExecutionSpeed.Virtual => "virtual",
            _ => "max",
        };
        string execution = executionModel == MachineExecutionModel.Hardware
            ? "hardware"
            : "functional";
        if (scenario == LaunchScenario.OsDubna)
        {
            return new MachineJobConfiguration
            {
                ExecutionModel = execution,
                Speed = speedName,
                NativeOs = "dubna",
                Drum25 = true,
                MemoryConfiguration = "dubna128k",
                EntryAddress = 512,
                ControlFlags = 1027,
                InstructionLimit = 0,
                Devices = new MachineDeviceConfiguration
                {
                    Media =
                    [
                        Media("dd-drum0", "drum", 1, 20, "dubdrum2.bin"),
                        Media("ms-drums-21-22", "drum", 0, 21, "dubdrum1.bin"),
                        Media("job-drum1", "drum", 0, 10, "dubdrum1.bin"),
                        Media("disk0-ms-and-catalogs", "disk", 0, 0, "disk9.bin"),
                        Media("disk4-libraries", "disk", 4, 4, "disk11.bin"),
                        Media("monsys-disk24", "disk", 24, 24, "disk9.bin"),
                    ],
                },
            };
        }
        return new MachineJobConfiguration
        {
            ExecutionModel = execution,
            Speed = speedName,
            NativeOs = "dispak",
            MemoryConfiguration = "extended512k",
            EntryAddress = 1024,
            ControlFlags = 1027,
            InstructionLimit = 0,
            ReadyMarker = "CM1",
            BootImage = new MachineBootImage { File = "boot_dispak.b6" },
            Devices = new MachineDeviceConfiguration
            {
                ScratchDrums = [0, 1],
                ScratchDisks = [new MachineScratchDisk { Unit = 6, Volume = 2052 }],
                Media =
                [
                    Media("md00-sbor2048", "disk", 0, 2048, "sbor2048.bin"),
                    Media("md01-svs2048", "disk", 1, 2148, "svs2048.bin"),
                    Media("md02-alt2048", "disk", 2, 2248, "alt2048.bin"),
                    Media("md05-krab2063", "disk", 5, 2063, "krab2063.bin"),
                    Media("md07-sbor2053", "disk", 7, 2053, "sbor2053.bin"),
                ],
            },
        };
    }

    private static MachineMediaAttachment Media(string role, string kind, int unit, long volumeId, string file) =>
        new()
        {
            Role = role,
            Kind = kind,
            Unit = unit,
            VolumeId = volumeId,
            File = file,
            Sha256 = "",
            ReadOnly = false,
            AllowUnwritten = true,
        };
}

internal sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;

    public InlineProgress(Action<T> handler) => _handler = handler;

    public void Report(T value) => _handler(value);
}

