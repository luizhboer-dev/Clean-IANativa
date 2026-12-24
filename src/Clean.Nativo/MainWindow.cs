using System.ComponentModel;
using System.Text.Json;
using Clean.Desktop.Input;
using Clean.Desktop.Vision;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Clean.Desktop;

internal sealed class MainWindow : Form
{
    private const string Origin = "https://clean-nativo.local";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly BindingStore store;
    private readonly string dataDirectory;
    private readonly ModelLibrary modelLibrary;
    private readonly WebView2 webView = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(16, 10, 23) };
    private readonly System.Windows.Forms.Timer focusTimer = new() { Interval = 15 };
    private NativeSession? session;
    private readonly ApostropheShortcut shortcut = new();
    private readonly AutomaticCapture automaticCapture = new();
    private AutomaticCaptureSettings automaticSettings = new();
    private bool automaticSuspended;
    private IDisposable? exclusiveInput;
    private bool usingWindowsInput;
    private bool mouseRedirected;
    private string inputMode = "auto";
    private int captureGeneration;
    private NativeMacroSettings macroSettings = NativeMacroSettings.Default;
    private readonly AimAssist aimAssist = new();
    private readonly AiVisionEngine aiVision = new();
    private readonly DiagnosticMonitor diagnostics = new();
    private DiagnosticPreferences diagnosticPreferences = new();
    private readonly System.Windows.Forms.Timer diagnosticTimer = new() { Interval = 1000 };
    private readonly NotifyIcon diagnosticIcon = new() { Icon = SystemIcons.Information, Text = "Clean Helper" };
    private DetectionOverlay? aiOverlay;
    private volatile bool windowActive;
    private const int WakeDelayMs = 3000;
    private bool optimized;
    private readonly InterfaceSleep interfaceSleep;
    private long lastCapturing;
    private string? sleepingNotice;
    private AiVisionSettings aiVisionSettings = AiVisionSettings.Default;
    private long lastAiPublish;
    private string? startupMessage;

    public MainWindow()
    {
        Text = "Clean IA Nativo";
        FormBorderStyle = FormBorderStyle.None;
        var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min(1409, workArea.Width), Math.Min(737, workArea.Height));
        StartPosition = FormStartPosition.CenterScreen;
        SizeChanged += (_, _) => ApplyRoundedRegion();
        DpiChanged += (_, _) => ApplyRoundedRegion();
        BackColor = Color.FromArgb(16, 10, 23);
        dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clean IA Nativo");
        store = new BindingStore(dataDirectory);
        try { diagnosticPreferences = store.LoadDiagnostics(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { startupMessage = "Não foi possível ler as preferências do assistente."; }
        diagnostics.SetEnabled(diagnosticPreferences.Enabled);
        diagnosticTimer.Tick += (_, _) => PublishDiagnostics();
        diagnosticIcon.BalloonTipClicked += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            Send(new { type = "open-diagnostics" });
        };
        modelLibrary = new ModelLibrary(Path.Combine(dataDirectory, "models"));
        Controls.Add(webView);
        interfaceSleep = new InterfaceSleep(webView, this);
        Shown += async (_, _) => await InitializeAsync();
        Activated += (_, _) =>
        {
            windowActive = true;
            UpdateInterfaceSleep();
            SynchronizeFocus();
        };
        Deactivate += (_, _) =>
        {
            windowActive = false;
            SynchronizeFocus();
            Publish();
        };
        focusTimer.Tick += (_, _) =>
        {
            UpdateAutomaticCapture();
            SynchronizeFocus();
            UpdateInterfaceSleep();
        };
        FormClosed += (_, _) =>
        {
            StopExclusiveInput();
            DeactivateSession();
            aiVision.Dispose();
            aiOverlay?.Dispose();
            focusTimer.Dispose();
            diagnosticTimer.Dispose();
            diagnosticIcon.Dispose();
        };
        aiVision.Aim = aimAssist;
        aiVision.Updated += OnAiVisionUpdated;
        aiVision.Status += message => BeginInvokeSafe(() => Notify(message));
        aiVision.Measured += diagnostics.ObserveVision;
        aiVision.Failed += error => diagnostics.ReportFailure("fault-vision", "A visão da IA parou",
            error, "Confira o modelo ONNX e o provider. Desative e reative a visão após corrigir o erro.", "ia", DiagnosticTime());

        try { macroSettings = store.LoadMacros(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            startupMessage = (startupMessage is null ? "" : startupMessage + " ")
                + "Não foi possível ler os macros salvos.";
        }
        try { aiVisionSettings = store.LoadAiVision(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            startupMessage = (startupMessage is null ? "" : startupMessage + " ")
                + "Não foi possível ler as preferências da IA.";
        }
        modelLibrary.Ensure();
        if (string.IsNullOrWhiteSpace(aiVisionSettings.ModelPath) || !File.Exists(aiVisionSettings.ModelPath))
        {
            string? pick = modelLibrary.First();
            if (pick is null)
            {
                string guess = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "Downloads", "call of duty warzone - COD Warzone 80K.onnx");
                if (File.Exists(guess))
                    pick = guess;
            }
            if (pick is not null)
                aiVisionSettings = aiVisionSettings with { ModelPath = pick };
        }
        try { automaticSettings = store.LoadAutomaticCapture(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            startupMessage = (startupMessage is null ? "" : startupMessage + " ")
                + "Não foi possível ler o modo de captura automática.";
        }
        try { optimized = store.LoadOptimized(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            startupMessage = (startupMessage is null ? "" : startupMessage + " ")
                + "Não foi possível ler o modo Otimizado. Ele foi desligado.";
        }
        try { inputMode = store.LoadInputMode(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            startupMessage = (startupMessage is null ? "" : startupMessage + " ")
                + "Não foi possível ler o modo de entrada salvo. Foi selecionado o modo automático.";
        }
        ProcessTuning.Apply(optimized);
    }

    private async Task InitializeAsync()
    {
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(dataDirectory, "WebViewNativo"));
            if (IsDisposed || Disposing) return;

            await webView.EnsureCoreWebView2Async(environment);
            if (IsDisposed || Disposing) return;

            var core = webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.SetVirtualHostNameToFolderMapping("clean-nativo.local", Path.Combine(AppContext.BaseDirectory, "Web"),
                CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationStarting += (_, args) => args.Cancel = !IsUiDocument(args.Uri);
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.WebMessageReceived += Receive;
            core.Navigate(Origin + "/index.html");
        }
        catch (Exception error) when (!IsDisposed && !Disposing)
        {
            webView.Hide();
            Controls.Add(new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Padding = new Padding(30),
                ForeColor = Color.White,
                Text = "Falha ao abrir a interface WebView2. Confira o runtime e a pasta Web." + Environment.NewLine + error.Message
            });
        }
    }

    private void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!IsUiDocument(args.Source)) return;

        try
        {
            var message = JsonSerializer.Deserialize<UiMessage>(args.WebMessageAsJson, JsonOptions);
            switch (message?.Type)
            {
                case "window":
                    WindowCommand(message.Action);
                    break;
                case "ready":
                    Publish();
                    diagnosticTimer.Start();
                    PublishDiagnostics();
                    SendModels();
                    if (startupMessage is not null)
                    {
                        Notify(startupMessage);
                        startupMessage = null;
                    }
                    if (aiVisionSettings.Enabled)
                        ApplyAiVision(aiVisionSettings, announce: false);
                    break;
                case "optimized":
                    SetOptimized(message.Down);
                    break;
                case "input-mode" when message.InputMode is "auto" or "windows":
                    if (inputMode == message.InputMode) break;
                    store.SaveInputMode(message.InputMode);
                    inputMode = message.InputMode;
                    StopExclusiveInput();
                    SynchronizeFocus();
                    Publish();
                    break;
                case "automatic-settings" when message.AutomaticSettings is { } automatic:
                    string process = automatic.ProcessName?.Trim() ?? "";
                    if (process.Length > 128) throw new ArgumentException("Nome de processo inválido.");
                    SaveAutomaticSettings(automatic with { ProcessName = process });
                    break;
                case "automatic-applications":
                    Send(new { type = "automatic-applications", applications = AutomaticCapture.Applications() });
                    break;
                case "activate":
                    if (message.Down) Activate();
                    else DeactivateSession();
                    break;
                case "macros" when message.NativeMacroSettings is { } settings:
                    settings = settings.Normalize();
                    store.SaveMacros(settings);
                    macroSettings = settings;
                    session?.ConfigureMacros(macroSettings);
                    Send(new { type = "macros", macroSettings });
                    Notify("Macros salvos.");
                    break;
                case "ai-vision" when message.AiVision is { } ai:
                    ApplyAiVision(ai.Normalize(), announce: true);
                    break;
                case "diagnostics-options" when message.Diagnostics is { } preferences:
                    store.SaveDiagnostics(preferences);
                    if (preferences.Enabled != diagnosticPreferences.Enabled) diagnostics.SetEnabled(preferences.Enabled);
                    diagnosticPreferences = preferences;
                    if (!preferences.Notifications) diagnosticIcon.Visible = false;
                    PublishDiagnostics();
                    break;
                case "diagnostics-clear":
                    diagnostics.ClearHistory();
                    PublishDiagnostics();
                    break;
                case "diagnostics-refresh":
                    PublishDiagnostics();
                    break;
                case "list-models":
                    SendModels();
                    break;
                case "import-model":
                    ImportModel();
                    break;
                case "open-samples":
                    Directory.CreateDirectory(SampleRecorder.Root);
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + SampleRecorder.Root + "\"") { UseShellExecute = true });
                    break;
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            Notify("Não foi possível concluir a operação. " + error.Message);
        }
    }

    private AiVisionSettings EffectiveAiVision => optimized ? aiVisionSettings.GameFirst() : aiVisionSettings;

    private void SetOptimized(bool enabled)
    {
        if (enabled == optimized) return;
        store.SaveOptimized(enabled);
        optimized = enabled;
        ProcessTuning.Apply(enabled);
        UpdateOverlay();
        aiVision.Apply(EffectiveAiVision);
        SynchronizeFocus();
        Publish();
        Notify(enabled ? "Modo Otimizado ligado." : "Modo Otimizado desligado.");
    }

    private void UpdateInterfaceSleep()
    {
        long now = Environment.TickCount64;
        if (session?.IsCapturing == true)
            lastCapturing = now;
        bool sleep = optimized && !windowActive && session is not null
            && now - lastCapturing < WakeDelayMs && lastCapturing != 0;
        if (!interfaceSleep.Update(sleep)) return;
        Publish();
        if (sleepingNotice is { } notice)
        {
            sleepingNotice = null;
            Notify(notice);
        }
    }

    private void StartExclusiveInput()
    {
        if (exclusiveInput is not null || session?.IsCapturing != true) return;

        var current = session;
        int generation = ++captureGeneration;

        void OnKey(int device, RawInput.Keyboard key)
        {
            if (key.MappedKey is not { } code)
            {
                QueueCapture(generation, () =>
                {
                    SynchronizeFocus();
                    if (generation == captureGeneration && shortcut.Pressed(key))
                        ToggleTarget();
                });
                return;
            }
            current.Track(code, key.Down);
            current.Key(-device, code, key.Down);
            QueueCapture(generation, () =>
            {
                if (shortcut.Pressed(key))
                    ToggleTarget();
            });
        }

        void OnMouse(int device, RawInput.Mouse mouse)
        {
            double receivedAt = System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0
                / System.Diagnostics.Stopwatch.Frequency;
            if (automaticSettings.Enabled && mouse.IsRelative && (mouse.X != 0 || mouse.Y != 0))
                automaticCapture.RelativeMotion(Environment.TickCount64);
            if (mouse.ButtonFlags != 0)
                current.Track(mouse);
            current.Mouse(-device, mouse);
        }

        void OnFailure(string error) => QueueCapture(generation, () =>
        {
            automaticSuspended = automaticSettings.Enabled;
            StopExclusiveInput();
            session?.Disarm();
            Publish();
            Notify(error);
        });

        try
        {
            if (inputMode == "windows")
            {
                exclusiveInput = new WindowsExclusiveInput(session.Target, key => OnKey(1, key),
                    mouse => OnMouse(11, mouse), _ => false, _ => { },
                    onMotion: mouse => OnMouse(11, mouse));
                usingWindowsInput = mouseRedirected = true;
            }
            else
            {
                try
                {
                    exclusiveInput = InterceptionInput.Start(session.Target, OnKey, OnMouse, OnFailure, _ => false, (_, _) => { });
                }
                catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException
                    or BadImageFormatException or InvalidOperationException)
                {
                    exclusiveInput = new WindowsExclusiveInput(session.Target, key => OnKey(1, key),
                        mouse => OnMouse(11, mouse), _ => false, _ => { },
                        onMotion: mouse => OnMouse(11, mouse));
                    usingWindowsInput = mouseRedirected = true;
                    Notify("Interception indisponível. Captura do Windows ativa.");
                }
            }
        }
        catch (Win32Exception error)
        {
            automaticSuspended = automaticSettings.Enabled;
            session?.Disarm();
            Publish();
            Notify(error.Message);
            return;
        }
        Publish();
    }

    private void QueueCapture(int generation, Action callback)
    {
        if (!IsHandleCreated || IsDisposed || Disposing) return;
        try
        {
            BeginInvoke(() =>
            {
                if (generation == captureGeneration && exclusiveInput is not null)
                    callback();
            });
        }
        catch (InvalidOperationException) { }
    }

    private void StopExclusiveInput()
    {
        captureGeneration++;
        exclusiveInput?.Dispose();
        exclusiveInput = null;
        usingWindowsInput = false;
        if (mouseRedirected)
        {
            mouseRedirected = false;
            if (session is not null && IsHandleCreated)
                RawInput.RegisterMouse(Handle);
        }
    }

    private void SynchronizeFocus()
    {
        bool changed = session?.UpdateFocus() == true;
        if (changed) StopExclusiveInput();

        if (session?.IsCapturing == true)
            StartExclusiveInput();
        else if (exclusiveInput is not null)
            StopExclusiveInput();

        if (changed) Publish();
    }

    private new void Activate()
    {
        if (session is not null) return;

        try
        {
            RawInput.Register(Handle);
            var mouseInjector = new NativeMouseInjector();
            var keyInjector = new NativeKeyInjector();
            session = new NativeSession(mouseInjector, keyInjector, OnSessionFailure, macroSettings, aimAssist);
            focusTimer.Start();
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
            Publish();
        }
        catch (Exception error)
        {
            RawInput.Unregister();
            Notify("Não foi possível iniciar a sessão. " + error.Message);
        }
    }

    private void DeactivateSession(bool publish = true)
    {
        focusTimer.Stop();
        Thread.CurrentThread.Priority = ThreadPriority.Normal;
        var current = session;
        session = null;
        automaticCapture.Reset();
        shortcut.Clear();
        StopExclusiveInput();
        current?.Dispose();
        if (publish)
        {
            Publish();
            UpdateInterfaceSleep();
        }
    }

    private void OnSessionFailure(NativeSession source, Exception error)
    {
        try
        {
            BeginInvoke(() =>
            {
                if (session != source) return;
                DeactivateSession();
                Notify("Falha na sessão nativa. " + error.Message);
            });
        }
        catch (InvalidOperationException) { }
    }

    private void ToggleTarget()
    {
        try
        {
            if (automaticSettings.Enabled)
            {
                automaticSuspended = !automaticSuspended;
                session?.Disarm();
                automaticCapture.Reset();
            }
            else
            {
                session?.ToggleTarget();
            }
        }
        catch (InvalidOperationException error) { Notify(error.Message); }
        StopExclusiveInput();
        SynchronizeFocus();
        Publish();
    }

    private void SaveAutomaticSettings(AutomaticCaptureSettings settings)
    {
        if (settings == automaticSettings) return;
        store.SaveAutomaticCapture(settings);
        automaticSettings = settings;
        automaticSuspended = false;
        automaticCapture.Reset();
        session?.Disarm();
        StopExclusiveInput();
        Publish();
    }

    private void UpdateAutomaticCapture()
    {
        var current = session;
        if (current is null || !automaticSettings.Enabled || automaticSuspended) return;

        nint target = automaticCapture.Target(automaticSettings.ProcessName);
        long now = Environment.TickCount64;
        bool capture = automaticCapture.Sample(target, now);
        if (current.HasTarget && current.Target != target)
        {
            current.Disarm();
            StopExclusiveInput();
            Publish();
        }
        if (capture == current.HasTarget) return;
        if (capture)
        {
            if (RawInput.GetForegroundWindow() != target) return;
            try { current.Arm(target); }
            catch (InvalidOperationException) { return; }
        }
        else
        {
            current.Disarm();
            StopExclusiveInput();
        }
        Publish();
    }

    protected override void WndProc(ref Message message)
    {
        if (session is not null)
        {
            nint parameter = message.LParam;
            switch (message.Msg)
            {
                case RawInput.Message:
                    ReceiveRawInput(parameter);
                    break;
                case RawInput.DeviceChangeMessage when message.WParam == 2:
                    shortcut.Clear();
                    break;
            }
        }
        base.WndProc(ref message);
    }

    private void ReceiveRawInput(nint packet)
    {
        RawInput.Read(packet,
            (device, key) =>
            {
                if (key.MappedKey is { } pressed)
                    session?.Track(pressed, key.Down);
                SynchronizeFocus();
                if (exclusiveInput is not null || session is not { } current) return;
                if (shortcut.Pressed(key))
                    ToggleTarget();
                else if (current.IsCapturing && key.MappedKey is { } code)
                    current.Key(device, code, key.Down);
            },
            (device, mouse) =>
            {
                if (mouse.ButtonFlags != 0)
                    session?.Track(mouse);
                SynchronizeFocus();
                if (automaticSettings.Enabled && mouse.IsRelative && (mouse.X != 0 || mouse.Y != 0))
                    automaticCapture.RelativeMotion(Environment.TickCount64);
                if (exclusiveInput is null)
                    session?.Mouse(device, mouse);
            });
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= 0x00020000 | 0x00080000;
            cp.ClassStyle |= 0x00020000;
            return cp;
        }
    }

    private void ApplyRoundedRegion()
    {
        if (WindowState == FormWindowState.Maximized || Width <= 0 || Height <= 0)
        {
            Region = null;
        }
        else
        {
            int d = (int)Math.Round(36 * DeviceDpi / 96.0);
            nint rgn = WindowChrome.CreateRoundRectRgn(0, 0, Width + 1, Height + 1, d, d);
            if (rgn != 0)
            {
                Region = Region.FromHrgn(rgn);
                WindowChrome.DeleteObject(rgn);
            }
        }
        Send(new { type = "window-state", maximized = WindowState == FormWindowState.Maximized });
    }

    private void WindowCommand(string? action)
    {
        switch (action)
        {
            case "drag" when WindowState != FormWindowState.Maximized:
                WindowChrome.ReleaseCapture();
                WindowChrome.SendMessage(Handle, 0x00A1, 2, 0);
                break;
            case "minimize":
                WindowState = FormWindowState.Minimized;
                break;
            case "maximize":
                MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
                WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
                break;
            case "close":
                Close();
                break;
        }
    }

    private void Publish() => Send(new
    {
        type = "state",
        inputMode,
        exclusive = exclusiveInput is not null,
        windowsInput = usingWindowsInput,
        active = session is not null,
        armed = session?.HasTarget == true,
        capturing = session?.IsCapturing == true,
        automaticSettings,
        automaticSuspended,
        optimized,
        macroSettings,
        aiVision = aiVisionSettings
    });

    private void Notify(string message)
    {
        if (interfaceSleep.Asleep)
            sleepingNotice = message;
        else
            Send(new { type = "notice", message });
    }

    private static bool IsUiDocument(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var target) && target.Query.Length == 0
        && target.GetLeftPart(UriPartial.Path) == Origin + "/index.html";

    private void Send(object message)
    {
        if (!interfaceSleep.Asleep)
            webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message, JsonOptions));
    }

    private sealed record UiMessage(string Type, bool Down,
        string? InputMode, string? Action,
        NativeMacroSettings? NativeMacroSettings,
        AutomaticCaptureSettings? AutomaticSettings,
        AiVisionSettings? AiVision,
        DiagnosticPreferences? Diagnostics = null);

    private static long DiagnosticTime() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0
        / System.Diagnostics.Stopwatch.Frequency);

    private void PublishDiagnostics()
    {
        if (webView.CoreWebView2 is null || IsDisposed || Disposing) return;
        var snapshot = diagnostics.Evaluate(DiagnosticTime(), new DiagnosticContext
        {
            Capturing = session?.IsCapturing == true,
            VisionEnabled = aiVisionSettings.Enabled, VisionRunning = aiVision.IsRunning,
            VisionLimited = optimized,
            AimEnabled = aiVisionSettings.Enabled && aiVisionSettings.AimEnabled, Dynamic = aiVisionSettings.AimDynamic,
            Force = aiVisionSettings.AimForce, ForceMax = aiVisionSettings.AimForceMax,
            WindowsInput = usingWindowsInput,
            ExclusiveInput = exclusiveInput is not null
        });
        Send(new { type = "diagnostics", snapshot, preferences = diagnosticPreferences, nowMs = DiagnosticTime() });
        if (diagnosticPreferences.Notifications && snapshot.Notification is { } issue)
        {
            Send(new { type = "diagnostic-alert", issue });
            if (session?.IsCapturing == true && !optimized)
            {
                diagnosticIcon.Visible = true;
                string text = issue.Title + ". " + issue.Suggestion;
                diagnosticIcon.ShowBalloonTip(8000, "Clean Helper", text.Length > 250 ? text[..247] + "…" : text,
                    issue.Severity == "error" ? ToolTipIcon.Error : ToolTipIcon.Warning);
            }
        }
    }

    private void SendModels()
    {
        var models = modelLibrary.List(aiVisionSettings.ModelPath)
            .Select(m => new { name = m.Name, path = m.Path }).ToArray();
        Send(new { type = "ai-models", models, current = aiVisionSettings.ModelPath, folder = modelLibrary.Directory });
    }

    private void ImportModel()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Importar modelo ONNX",
            Filter = "Modelos ONNX (*.onnx)|*.onnx",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string dest;
        try { dest = modelLibrary.Import(dialog.FileName); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or FileNotFoundException)
        {
            Notify("Falha ao importar o modelo. " + error.Message);
            return;
        }
        SendModels();
        ApplyAiVision(aiVisionSettings with { ModelPath = dest }, announce: false);
        Notify("Modelo importado: " + Path.GetFileName(dest));
    }

    private void ApplyAiVision(AiVisionSettings next, bool announce)
    {
        aiVisionSettings = next;
        store.SaveAiVision(next);
        aimAssist.Configure(next);
        UpdateOverlay();
        aiVision.Apply(EffectiveAiVision);
        Send(new { type = "ai-vision", aiVision = aiVisionSettings });
        if (announce)
            Notify(next.Enabled ? "IA ASSIST atualizada." : "IA ASSIST desligada.");
    }

    private void UpdateOverlay()
    {
        bool want = EffectiveAiVision is { Enabled: true, ShowOverlay: true };
        if (want) aiOverlay ??= new DetectionOverlay();
        aiOverlay?.SetVisible(want);
    }

    private void OnAiVisionUpdated(IReadOnlyList<Detection> detections, double fps, Point center, int radius)
    {
        if (EffectiveAiVision.ShowOverlay)
            aiOverlay?.Render(detections, center, radius, aiVisionSettings.ShowBoxes, aiVisionSettings.ShowFovRing, aiVisionSettings.FovDrawingColor());
        long now = Environment.TickCount64;
        if (now - lastAiPublish < (windowActive ? 200 : 1000)) return;
        lastAiPublish = now;
        int count = detections.Count;
        bool running = aiVision.IsRunning;
        BeginInvokeSafe(() => Send(new { type = "ai-vision-runtime", running, fps, count }));
    }

    private void BeginInvokeSafe(Action action)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired) BeginInvoke(action);
        else action();
    }
}
