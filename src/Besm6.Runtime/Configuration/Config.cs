using Besm6.Runtime.Storage;
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Besm6.Runtime.Configuration
{
    /// <summary>
    /// Конфигурация симулятора БЭСМ‑6 (загружается из besm6.json).
    /// </summary>
    public sealed class Config
    {
        /// <summary>
        /// Путь к каталогу лент (tapes).
        /// </summary>
        [JsonPropertyName("tapes")]
        public string? Tapes { get; set; }

        /// <summary>
        /// Путь к образу диска.
        /// </summary>
        [JsonPropertyName("disk")]
        public string? Disk { get; set; }

        /// <summary>
        /// Путь к образу барабана.
        /// </summary>
        [JsonPropertyName("drum")]
        public string? Drum { get; set; }

        /// <summary>Optional directory containing pristine OS Dubna images.</summary>
        [JsonPropertyName("osDubnaImages")]
        public string? OsDubnaImages { get; set; }

        /// <summary>Optional directory containing separately distributed DISPAK images.</summary>
        [JsonPropertyName("dispakImages")]
        public string? DispakImages { get; set; }

        /// <summary>
        /// Предел инструкций для команды `run`.
        /// </summary>
        [JsonPropertyName("defaultLimit")]
        public long DefaultLimit { get; set; } = 20_000_000;

        /// <summary>
        /// Предел инструкций для команды `check`.
        /// </summary>
        [JsonPropertyName("checkLimit")]
        public long CheckLimit { get; set; } = 5_000;

        /// <summary>
        /// Базовый адрес загрузки (в восьмеричной системе счисления).
        /// </summary>
        [JsonPropertyName("loadBase")]
        public string? LoadBaseOctal { get; set; } = "1000";

        /// <summary>
        /// Объём ядра памяти (в словах).
        /// </summary>
        [JsonPropertyName("memorySize")]
        public int MemorySize { get; set; } = 32768;
        [JsonPropertyName("bufferedMemory")]
        public bool BufferedMemory { get; set; }
        /// <summary>Functional supervisor CPU/MMU with explicit hosted Dubna services, not a booted guest OS.</summary>
        [JsonPropertyName("supervisorHostedServices")]
        public bool SupervisorHostedServices { get; set; }

        /// <summary>
        /// E50 067 (DATE*): использовать реальное системное время (localtime).
        /// Флаг -r отключает эту опцию и возвращает фиксированную дату.
        /// </summary>
        [JsonPropertyName("useWallClock")]
        public bool UseWallClock { get; set; } = true;

        [JsonPropertyName("speed")]
        public ExecutionSpeed Speed { get; set; } = ExecutionSpeed.Max;

        /// <summary>
        /// Включить модель часов CTIME/STIME с разрешением 20 мс.
        /// </summary>
        [JsonPropertyName("guestClock")]
        public bool GuestClock { get; set; }

        /// <summary>Opt in to batched execution with active memory watchpoints.
        /// Watch checks remain enabled; fetch watches and observers still use Step.</summary>
        [JsonPropertyName("memoryWatchpointBatching")]
        public bool MemoryWatchpointBatching { get; set; }

        /// <summary>Settings for the opt-in hosted Dubna JIT.</summary>
        [JsonPropertyName("jit")]
        public JitConfig Jit { get; set; } = new();

        private double _originalTimeFactor = Besm6.Runtime.Timing.HostedTimingParameters.Default.ModelTimeFactor;
        private double _originalMathFactor = Besm6.Runtime.Timing.HostedTimingParameters.Default.MathFactor;

        /// <summary>Empirical CPU-time scale used only by hosted original execution.</summary>
        [JsonPropertyName("originalTimeFactor")]
        public double OriginalTimeFactor
        {
            get => _originalTimeFactor;
            set => _originalTimeFactor = Besm6.Runtime.Timing.HostedTimingParameters.PositiveFinite(value, nameof(OriginalTimeFactor));
        }

        /// <summary>Multiplier for estimated elementary-function costs in hosted original.</summary>
        [JsonPropertyName("originalMathFactor")]
        public double OriginalMathFactor
        {
            get => _originalMathFactor;
            set => _originalMathFactor = Besm6.Runtime.Timing.HostedTimingParameters.PositiveFinite(value, nameof(OriginalMathFactor));
        }

        /// <summary>Legacy compatibility: rewrite *forex as *fortran instead of invoking FOREX.</summary>
        [JsonPropertyName("forexAsFortran")]
        public bool ForexAsFortran { get; set; }

        [JsonIgnore]
        private string? SourceDirectory { get; set; }

        /// <summary>
        /// Загружает конфигурацию из файла.
        /// Если путь не указан явно, ищет besm6.json рядом с исполняемым файлом или в текущей директории.
        /// При неявном поиске отсутствующий файл означает использование значений по умолчанию;
        /// при явно указанном пути отсутствие файла вызовет исключение.
        /// </summary>
        public static Config Load(string? path = null)
        {
            bool explicitPath = path != null;
            if (path == null)
            {
                // Ищем besm6.json рядом с exe или в текущей директории
                path = Path.Combine(AppContext.BaseDirectory, "besm6.json");
                if (!File.Exists(path))
                    path = "besm6.json";
            }

            if (!File.Exists(path))
            {
                if (explicitPath)
                    throw new FileNotFoundException("Configuration file not found", path);
                return new Config();
            }

            string fullPath = Path.GetFullPath(path);
            string json = File.ReadAllText(fullPath);
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            Config config = JsonSerializer.Deserialize<Config>(json, opts) ?? new Config();
            config.Jit ??= new JitConfig();
            config.SourceDirectory = Path.GetDirectoryName(fullPath);
            return config;
        }

        /// <summary>
        /// Разрешает относительный путь к ресурсу с учётом расположения конфигурации,
        /// текущего каталога и стандартных директорий.
        /// </summary>
        public string ResolvePath(string relative)
        {
            if (Path.IsPathRooted(relative) && (File.Exists(relative) || Directory.Exists(relative)))
                return Path.GetFullPath(relative);

            if (SourceDirectory != null)
            {
                string fromConfig = Path.Combine(SourceDirectory, relative);
                if (File.Exists(fromConfig) || Directory.Exists(fromConfig))
                    return Path.GetFullPath(fromConfig);
            }

            if (File.Exists(relative) || Directory.Exists(relative))
                return Path.GetFullPath(relative);

            string fromApp = Path.Combine(AppContext.BaseDirectory, relative);
            if (File.Exists(fromApp) || Directory.Exists(fromApp))
                return Path.GetFullPath(fromApp);

            if (string.Equals(relative.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                              "tapes", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(TapeImage.DefaultTapesDir());

            return Path.GetFullPath(SourceDirectory == null
                ? relative
                : Path.Combine(SourceDirectory, relative));
        }
    }

    /// <summary>Opt-in JIT cache/block settings loaded from the runtime configuration.</summary>
    public sealed class JitConfig
    {
        [JsonPropertyName("compileThreshold")]
        public int CompileThreshold { get; set; } = 1024;

        [JsonPropertyName("maxBlockInstructions")]
        public int MaxBlockInstructions { get; set; } = 64;

        [JsonPropertyName("profile")]
        public string Profile { get; set; } = "dubna-core";
    }
}
