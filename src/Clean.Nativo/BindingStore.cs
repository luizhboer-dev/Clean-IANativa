using System.Text.Json;
using Clean.Desktop.Input;
using Clean.Desktop.Vision;

namespace Clean.Desktop;

internal sealed class BindingStore(string directory)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string macrosPath = Path.Combine(directory, "macros.json");
    private readonly string nativeKeysPath = Path.Combine(directory, "native-keys.json");
    private readonly string optimizedPath = Path.Combine(directory, "optimized.json");
    private readonly string automaticCapturePath = Path.Combine(directory, "automatic-capture.json");
    private readonly string aiVisionPath = Path.Combine(directory, "ai-vision.json");
    private readonly string inputModePath = Path.Combine(directory, "input-mode.json");
    private readonly string mouseSensitivityPath = Path.Combine(directory, "mouse-sensitivity.json");
    private readonly string diagnosticsPath = Path.Combine(directory, "diagnostics.json");

    public NativeMacroSettings LoadMacros()
    {
        if (!File.Exists(macrosPath))
            return NativeMacroSettings.Default;

        using var source = File.OpenRead(macrosPath);
        var settings = JsonSerializer.Deserialize<NativeMacroSettings>(source, JsonOptions);
        return settings?.Normalize() ?? NativeMacroSettings.Default;
    }

    public void SaveMacros(NativeMacroSettings settings) => Write(macrosPath, settings);

    public string[] LoadNativeKeys()
    {
        if (!File.Exists(nativeKeysPath))
            return [];

        using var source = File.OpenRead(nativeKeysPath);
        return NativeKeys.Normalize(JsonSerializer.Deserialize<string[]>(source, JsonOptions));
    }

    public void SaveNativeKeys(string[] keys) => Write(nativeKeysPath, keys);

    public bool LoadOptimized()
    {
        if (!File.Exists(optimizedPath))
            return false;

        using var source = File.OpenRead(optimizedPath);
        return JsonSerializer.Deserialize<bool>(source, JsonOptions);
    }

    public void SaveOptimized(bool enabled) => Write(optimizedPath, enabled);

    public AutomaticCaptureSettings LoadAutomaticCapture()
    {
        if (!File.Exists(automaticCapturePath))
            return new();
        using var source = File.OpenRead(automaticCapturePath);
        return JsonSerializer.Deserialize<AutomaticCaptureSettings>(source, JsonOptions) ?? new();
    }

    public void SaveAutomaticCapture(AutomaticCaptureSettings settings) => Write(automaticCapturePath, settings);

    public AiVisionSettings LoadAiVision()
    {
        if (!File.Exists(aiVisionPath))
            return AiVisionSettings.Default;
        using var source = File.OpenRead(aiVisionPath);
        return (JsonSerializer.Deserialize<AiVisionSettings>(source, JsonOptions) ?? AiVisionSettings.Default).Normalize();
    }

    public void SaveAiVision(AiVisionSettings settings) => Write(aiVisionPath, settings);

    public string LoadInputMode()
    {
        if (!File.Exists(inputModePath))
            return "auto";

        using var source = File.OpenRead(inputModePath);
        return JsonSerializer.Deserialize<string>(source, JsonOptions) switch
        {
            "windows" => "windows",
            "shared" => "shared",
            _ => "auto"
        };
    }

    public void SaveInputMode(string mode) => Write(inputModePath, mode);

    public double LoadMouseSensitivity()
    {
        if (!File.Exists(mouseSensitivityPath))
            return 0.5;

        using var source = File.OpenRead(mouseSensitivityPath);
        double val = JsonSerializer.Deserialize<double>(source, JsonOptions);
        return val > 0 ? val : 0.5;
    }

    public void SaveMouseSensitivity(double sensitivity) => Write(mouseSensitivityPath, sensitivity);

    public DiagnosticPreferences LoadDiagnostics()
    {
        if (!File.Exists(diagnosticsPath))
            return new();
        using var source = File.OpenRead(diagnosticsPath);
        return JsonSerializer.Deserialize<DiagnosticPreferences>(source, JsonOptions) ?? new();
    }

    public void SaveDiagnostics(DiagnosticPreferences preferences) => Write(diagnosticsPath, preferences);

    private void Write<T>(string destination, T value)
    {
        Directory.CreateDirectory(directory);
        string staged = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            using (var target = new FileStream(staged, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(target, value, JsonOptions);
                target.Flush(flushToDisk: true);
            }

            File.Move(staged, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged))
                File.Delete(staged);
        }
    }
}
