using Dalamud.Interface.ManagedFontAtlas;
using AethertekUI;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System.Numerics;
using Dalamud.Game.Command;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.ClientState.Objects;
using Dalamud.Game.Text.Evaluator;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.IoC;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DhogGPT.Managers;
using DhogGPT.Models;
using DhogGPT.Services;
using DhogGPT.Services.Chat;
using DhogGPT.Services.Diagnostics;
using DhogGPT.Services.Translation;
using DhogGPT.Services.Translation.Providers;
using DhogGPT.Windows;

namespace DhogGPT;

public sealed partial class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IKeyState KeyState { get; private set; } = null!;
    [PluginService] internal static IDtrBar DtrBar { get; private set; } = null!;
    [PluginService] internal static IContextMenu ContextMenu { get; private set; } = null!;
    [PluginService] internal static ISeStringEvaluator SeStringEvaluator { get; private set; } = null!;
    [PluginService] internal static ITextureProvider Textures { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/dhoggpt";
    private const string AliasCommandName = "/dgpt";
    private const string ShortAliasCommandName = "/dog";
    public const string DisplayName = "DhogGPT";
    public const string SupportUrl = "https://ko-fi.com/mcvaxius";
    public const string DiscordUrl = "https://discord.gg/ac6gjDvR8R";
    public const string DiscordFeedbackNote = "Scroll down to \"The Dumpster Fire\" channel to discuss issues / suggestions for specific plugins.";

    internal AethertekUI.MaterialTitlebarStatus? TitlebarStatus
    {
        get
        {
            if (!Configuration.UiShowTitlebarStatus) return null;
            var state = UiText.T(Configuration.PluginEnabled ? "On" : "Off");
            var pending = UiText.F("{0} pending", TranslationCoordinator.PendingCount);
            var concise = state + " \u00b7 " + pending;
            var language = UiText.T(LanguageRegistry.GetName(Configuration.IncomingTargetLanguage));
            var details = state + " \u00b7 " + language + " \u00b7 " + pending;
            return new(Configuration.UiDetailedTitlebarStatus ? details : concise, concise, details);
        }
    }

    public Configuration Configuration { get; }
    public WindowSystem WindowSystem { get; } = new("DhogGPT");
    public LinkPayloadManager LinkPayloadManager { get; }
    public LanguageRegistryService LanguageRegistry { get; }
    public SessionHealthService SessionHealth { get; }
    public TranslationCacheService TranslationCache { get; }
    public LibreTranslateProvider TranslationProvider { get; }
    public TranslationCoordinator TranslationCoordinator { get; }
    public ChatTranslationService ChatTranslationService { get; }
    public ChatLogService ChatLogService { get; }
    public SupplementalLogChannelService SupplementalLogChannelService { get; }
    public VanillaChatWindowService VanillaChatWindowService { get; }

    private AethertekUI.Dalamud.MaterialTextHost shapedText = null!;
    private UiText uiText = null!;
    private DhogGptFonts uiFonts = null!;
    private MaterialTheme uiTheme = null!;
    private MaterialUiSoundPlayer? uiSounds;
    private readonly Dictionary<Dalamud.Interface.Windowing.Window, Dalamud.Interface.Windowing.TitleBarButton> soundTitleBars = new();
    private readonly Dictionary<Dalamud.Interface.Windowing.Window, AethertekUI.Dalamud.MaterialAppearanceTitleBar> appearanceTitleBars = new();
    private readonly MaterialWindowFold fontStatusFold = new();
    private readonly MaterialWindowDecorations fontStatusDecorations = new();
    private readonly MaterialWindowOpacity fontStatusOpacity = new();
    private MaterialOptions<string> uiLanguages = null!;
    private string appliedUiLanguage = "";
    private bool loadedChatFonts;
    private uint appliedUiAccent = uint.MaxValue;
    private Vector3 uiAccentDraft;
    private MaterialColorSettings colorDraft = new();
    private MaterialColorSettings? appliedColors;
    private MaterialColorSettings? appliedSavedColors;
    private int checkedFontGeneration = -1;
    private bool uiFontIssueLogged;
    private readonly MainWindow mainWindow;
    private readonly ConfigWindow configWindow;
    private readonly FirstUseGuideWindow firstUseGuideWindow;
    private readonly Dictionary<string, MainWindow> detachedConversationWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> detachedConversationAssignments = new(StringComparer.OrdinalIgnoreCase);
    private IDtrBarEntry? dtrEntry;
    private bool pendingLoginWindowRestore;
    private bool restoreLoginWindowStateWhenCharacterReady = true;
    private bool wasUltraCompactSlashDown;
    private bool wasUltraCompactEnterDown;
    private int nextDetachedWindowNumber = 1;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        NormalizeLegacyConfiguration();
        NormalizeChatModeConfiguration();
        InitializeConversationVisibilityDefaults();
        RefreshUiText();

        LinkPayloadManager = new LinkPayloadManager();
        LanguageRegistry = new LanguageRegistryService();
        SessionHealth = new SessionHealthService();
        TranslationCache = new TranslationCacheService();
        TranslationProvider = new LibreTranslateProvider(Configuration);
        TranslationCoordinator = new TranslationCoordinator(Configuration, TranslationCache, TranslationProvider, SessionHealth);
        ChatLogService = new ChatLogService(TranslationCoordinator);
        ChatTranslationService = new ChatTranslationService(Configuration, TranslationCoordinator);
        SupplementalLogChannelService = new SupplementalLogChannelService(ChatLogService);

        mainWindow = new MainWindow(this, LanguageRegistry, TranslationCoordinator, SessionHealth, ChatLogService);
        configWindow = new ConfigWindow(this, LanguageRegistry);
        firstUseGuideWindow = new FirstUseGuideWindow(this);
        VanillaChatWindowService = new VanillaChatWindowService(() => ShouldSuppressVanillaChatWindow() && mainWindow.IsOpen);

        WindowSystem.AddWindow(mainWindow);
        WindowSystem.AddWindow(configWindow);
        WindowSystem.AddWindow(firstUseGuideWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open DhogGPT. Use /dhoggpt config for settings, /dhoggpt ultra for ultra compact mode, /dhoggpt ws to reset window positions, or /dhoggpt j to jump the main window somewhere visible.",
        });

        CommandManager.AddHandler(AliasCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Alias for /dhoggpt.",
        });

        CommandManager.AddHandler(ShortAliasCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Short alias for /dhoggpt.",
        });

        PluginInterface.UiBuilder.Draw += DrawUi;
        PluginInterface.UiBuilder.ResizeBuffers += ReleaseGlassResources;
        PluginInterface.UiBuilder.OpenConfigUi += OpenConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += OpenMainUi;

        SetupDtrBar();
        UpdateDtrBar();
        ContextMenu.OnMenuOpened += OnContextMenuOpened;
        ClientState.Login += OnLogin;
        Framework.Update += OnFrameworkUpdate;
        pendingLoginWindowRestore = false;

        Log.Information("[DhogGPT] Plugin loaded.");
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= DrawUi;
        PluginInterface.UiBuilder.ResizeBuffers -= ReleaseGlassResources;
        glassImagePicker.Reset();
        ReleaseWindowResources();
        uiText?.Dispose();
        PluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;

        CommandManager.RemoveHandler(AliasCommandName);
        CommandManager.RemoveHandler(ShortAliasCommandName);
        CommandManager.RemoveHandler(CommandName);

        Framework.Update -= OnFrameworkUpdate;
        ClientState.Login -= OnLogin;
        WindowSystem.RemoveAllWindows();

        dtrEntry?.Remove();
        ContextMenu.OnMenuOpened -= OnContextMenuOpened;
        foreach (var detachedWindow in detachedConversationWindows.Values.ToList())
            detachedWindow.Dispose();

        detachedConversationWindows.Clear();
        detachedConversationAssignments.Clear();
        firstUseGuideWindow.Dispose();
        mainWindow.Dispose();
        configWindow.Dispose();
        LinkPayloadManager.Dispose();
        VanillaChatWindowService.Dispose();
        SupplementalLogChannelService.Dispose();
        ChatLogService.Dispose();
        ChatTranslationService.Dispose();
        TranslationCoordinator.Dispose();
        TranslationProvider.Dispose();

        Log.Information("[DhogGPT] Plugin unloaded.");
    }


    private void DrawUiContent()
    {
        using var shaping = shapedText.Push();
        using var text = uiText.Enter();
        if (!uiFonts.Ready)
        {
            if (!uiFontIssueLogged && uiFonts.LoadException is { } error)
            { Log.Error(error, "[DhogGPT] Required UI fonts failed to load."); uiFontIssueLogged = true; }
            DrawFontStatus(uiFonts.LoadException is null); return;
        }
        if (checkedFontGeneration != uiFonts.Generation)
        {
            try { var generation=uiFonts.Generation;
                foreach(var size in uiFonts.Roles.Select(role => DhogGptPresentation.FontSizes[(int)role]).Distinct()) shapedText.Renderer.CheckGlyphs(uiText.RequiredText,size*4/3*ImGuiHelpers.GlobalScale);
                uiFonts.CheckGlyphs(uiText.RequiredText);
                var hindiLabel = UiText.Languages.Single(l => l.Code == "hi").Name;
                var hindiAvailable = true;
                foreach (var size in uiFonts.Roles.Select(role => DhogGptPresentation.FontSizes[(int)role]).Distinct())
                    hindiAvailable &= shapedText.Renderer.TryCheckGlyphs([hindiLabel], size * 4 / 3 * ImGuiHelpers.GlobalScale, out _);
                uiLanguages.Replace(UiText.Languages.Select(l => new MaterialOption<string>(l.Code, l.Code,
                    l.Code == "hi" && !hindiAvailable ? "Hindi (unavailable)" : l.Name,
                    l.Code == "hi" && !hindiAvailable)).ToArray());
                checkedFontGeneration=generation; }
            catch(Exception error) { if(!uiFontIssueLogged) { Log.Error(error,"[DhogGPT] Required UI glyph coverage failed.");uiFontIssueLogged=true; }DrawFontStatus(false);return; }
        }
        DhogGptPresentation.Compact=Configuration.UiCompact;
        uiTheme.Density=Configuration.UiCompact?MaterialDensity.Compact:MaterialDensity.Standard;
        using var theme=MaterialTheme.Push(uiTheme,ImGuiHelpers.GlobalScale,Configuration.UiStylingEnabled ? MaterialStyleMode.ColorsOnly : MaterialStyleMode.Native);
        using var geometry=new MaterialStyleScope();
        var s=ImGuiHelpers.GlobalScale;var compact=Configuration.UiCompact;
        if (Configuration.UiStylingEnabled)
        {
        geometry.Style(ImGuiStyleVar.WindowPadding,new Vector2(compact?10:16,compact?8:12)*s);
        geometry.Style(ImGuiStyleVar.FramePadding,new Vector2(compact?8:12,compact?5:8)*s);
        geometry.Style(ImGuiStyleVar.ItemSpacing,new Vector2(compact?8:12,compact?6:10)*s);
        geometry.Style(ImGuiStyleVar.CellPadding,new Vector2(compact?8:14,compact?6:10)*s);
        geometry.Style(ImGuiStyleVar.FrameRounding,4*s);
        geometry.Style(ImGuiStyleVar.ChildRounding,4*s);
        geometry.Style(ImGuiStyleVar.FrameBorderSize,s);
        }
        using var font=uiFonts.Push(UiFontRole.Body);
        using var chrome = MaterialWindowChrome.Push();
        PrepareAppearanceTitleBars(WindowSystem);
        WindowSystem.Draw();
    }
    private void DrawFontStatus(bool loading)
    {
        using var background = MaterialSkin.PushBackgroundRenderer(null, false, 0);
        using var statusPalette = MaterialTheme.Push(uiTheme, ImGuiHelpers.GlobalScale, Configuration.UiStylingEnabled ? MaterialStyleMode.ColorsOnly : MaterialStyleMode.Native);
        using var statusChrome = MaterialWindowChrome.Push();
        ImGui.SetNextWindowSize(new Vector2(460 * ImGuiHelpers.GlobalScale, 0), ImGuiCond.Always);
        fontStatusFold.PreDraw("DhogGPT##UiFontStatus", null, null, reducedMotion: !Configuration.UiStylingEnabled,
            prepareDecorations: Configuration.UiStylingEnabled ? fontStatusDecorations.Prepare : null);
        try
        {
            bool visible;
            var statusFlags = ImGuiWindowFlags.AlwaysAutoResize;
            if (Configuration.UiWindowsLocked) statusFlags |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize;
            using (MaterialSkin.BackdropStyle())
                visible = ImGui.Begin("DhogGPT##UiFontStatus", statusFlags);
            if (visible)
            {
                MaterialSkin.Backdrop();
                fontStatusDecorations.Paint();
                ImGui.TextWrapped(appliedUiLanguage == "hi" && !loading ? "Hindi UI fonts are unavailable. Use English to continue."
                    : loading ? "Loading UI fonts..." : "UI fonts failed to load. See the plugin log.");
                if (appliedUiLanguage == "hi" && !loading && ImGui.Button("Use English"))
                {
                    Configuration.UiLanguage = "en";
                    Configuration.Save();
                }
            }
        }
        finally
        {
            ImGui.End();
            fontStatusDecorations.Paint();
            fontStatusFold.PostDraw();
            ApplyWindowOpacity(fontStatusOpacity, "DhogGPT##UiFontStatus");
        }
    }
    private void RefreshUiText()
    {
        var language = UiText.Languages.Any(l => l.Code == Configuration.UiLanguage) ? Configuration.UiLanguage : "en";
        if (uiText?.Language == language) return;
        uiText?.Dispose();
        uiText = new(language, role => uiFonts.Push(role));
        if (dtrEntry is not null) UpdateDtrBar();
    }

    private void ApplyUiAppearance()
    {
        var language = uiText.Language;
        var chat = mainWindow.IsOpen || detachedConversationWindows.Values.Any(window => window.IsOpen);
        if (uiFonts is null || language != appliedUiLanguage || chat != loadedChatFonts)
        {
            uiFonts?.Dispose();
            uiFonts = null!;
            if (language != appliedUiLanguage)
            {
                shapedText?.Dispose();
                shapedText = null!;
            }
            shapedText ??= new(Textures);
            var ranges = uiText.GlyphRanges();
            var chatRanges = chat ? uiText.GlyphRanges(includeChat: true) : ranges;
            var atlas = PluginInterface.UiBuilder.CreateFontAtlas(FontAtlasAutoRebuildMode.OnNewFrame, true, "DhogGPT UI");
            uiFonts = new(atlas, ranges, chatRanges, language, PluginInterface.AssemblyLocation.DirectoryName!, chat);
            uiLanguages = new(UiText.Languages.Select(l => new MaterialOption<string>(l.Code, l.Code, l.Name)).ToArray());
            appliedUiLanguage = language;
            loadedChatFonts = chat;
            checkedFontGeneration = -1;
            uiFontIssueLogged = false;
        }
        var savedColors = Configuration.UiColors ?? new MaterialColorSettings();
        if (savedColors != appliedSavedColors)
        {
            colorDraft = savedColors;
            appliedSavedColors = savedColors;
        }
        if (uiTheme is null || appliedUiAccent != (Configuration.UiAccentRgb & 0xFFFFFF) || colorDraft != appliedColors)
        {
            appliedUiAccent=Configuration.UiAccentRgb&0xFFFFFF;
            appliedColors = colorDraft;
            uiTheme=DhogGptPresentation.Theme(appliedUiAccent, colorDraft);
            uiTheme.Feedback = PlayUiSound;
            DhogGptPresentation.UltraTheme.Feedback = PlayUiSound;
            var rgb=DhogGptPresentation.Rgb(appliedUiAccent);uiAccentDraft=new(rgb.X,rgb.Y,rgb.Z);
        }
        uiTheme.HighlightContrastPercent = Configuration.UiHighlightContrastPercent;
        DhogGptPresentation.UltraTheme.HighlightContrastPercent = Configuration.UiHighlightContrastPercent;
        if (!Configuration.UiStylingEnabled || !uiTheme.IsLcars || Configuration.UiSoundsMuted) ReleaseUiSounds();
    }
    private void PlayUiSound(MaterialUiSoundCue cue)
    {
        if (Configuration.UiStylingEnabled && uiTheme.IsLcars && !Configuration.UiSoundsMuted) (uiSounds ??= new()).TryPlay(cue);
    }
    private void SetUiSoundsMuted(bool muted)
    {
        Configuration.UiSoundsMuted = muted;
        if (muted) ReleaseUiSounds();
        Configuration.Save();
    }
    internal void DrawUiAppearance()
    {
        DrawTitleBarColour();
        ImGui.Spacing();
        DrawUiLanguage();
    }
    internal void DrawUiLanguage()
    {
        var language = appliedUiLanguage;
        if (!MaterialAppearanceSelector.DrawLanguage("appearance", ref language, uiLanguages, 130)) return;
        Configuration.UiLanguage = language; Configuration.Save();
    }

    internal void DrawUiCompact(bool header=false)
    {
        var value=Configuration.UiCompact;
        if(UiGui.Checkbox("##UiCompact",ref value,header?"C":"Compact mode"))
        { Configuration.UiCompact=value;Configuration.Save(); }
        if(ImGui.IsItemHovered())UiGui.SetTooltip("Compact mode");
    }

    public void ToggleMainUi()
    {
        Log.Information($"[DhogGPT] ToggleMainUi requested: mainOpen={mainWindow.IsOpen}, ultraCompact={IsUltraCompactModeConfigured()}");
        if (!mainWindow.IsOpen)
            mainWindow.ApplySavedPositionForCurrentCharacter();

        mainWindow.Toggle();
    }

    public void OpenMainUi()
    {
        Log.Information($"[DhogGPT] OpenMainUi requested: mainOpen={mainWindow.IsOpen}, ultraCompact={IsUltraCompactModeConfigured()}");
        if (!mainWindow.IsOpen)
            mainWindow.ApplySavedPositionForCurrentCharacter();

        mainWindow.IsOpen = true;
        mainWindow.RequestSimpleComposerFocus();
    }

    public void JumpMainWindowToRandomVisibleLocation()
    {
        Log.Information("[DhogGPT] Queued a random visible jump for the main window via /dgpt j.");
        mainWindow.QueueRandomVisibleJump();
        mainWindow.IsOpen = true;
        mainWindow.RequestSimpleComposerFocus();
        PrintStatus("Queued a random visible jump for the DhogGPT main window.");
    }

    public void ToggleConfigUi()
    {
        if (!configWindow.IsOpen)
            configWindow.ApplySavedPositionForCurrentCharacter();

        configWindow.Toggle();
    }

    public void OpenConfigUi()
    {
        if (!configWindow.IsOpen)
            configWindow.ApplySavedPositionForCurrentCharacter();

        configWindow.IsOpen = true;
    }

    public void OpenFirstUseGuide() => firstUseGuideWindow.IsOpen = true;

    public void PrintStatus(string message)
    {
        ChatGui.Print(new XivChatEntry
        {
            Type = XivChatType.Echo,
            Message = $"[DhogGPT] {message}",
        });
    }

    public void SetPluginEnabled(bool enabled, bool printStatus = false)
    {
        Configuration.PluginEnabled = enabled;
        Configuration.Save();
        UpdateDtrBar();

        if (printStatus)
            PrintStatus(enabled ? "Plugin enabled." : "Plugin disabled.");
    }

    public bool IsUltraCompactModeConfigured()
        => Configuration.UseSimpleChatMode &&
           Configuration.CompactSimpleChatMode;

    public bool ShouldSuppressVanillaChatWindow()
        => IsUltraCompactModeConfigured() &&
           Configuration.SuppressVanillaChatWindow;

    public void SetUltraCompactMode(bool enabled, bool printStatus = false)
    {
        if (enabled)
            ApplyUltraCompactConfiguration();
        else
            ApplyRegularModeConfiguration();

        Configuration.Save();
        if (enabled)
            OpenMainUi();

        if (printStatus)
            PrintStatus(enabled
                ? "Ultra compact mode enabled."
                : "Ultra compact mode disabled.");
    }

    public void MarkFirstUseGuideSeen()
    {
        if (Configuration.HasSeenFirstUseGuide)
            return;

        Configuration.HasSeenFirstUseGuide = true;
        Configuration.Save();
    }

    private void NormalizeChatModeConfiguration()
    {
        if (IsUltraCompactModeConfigured())
        {
            if (!Configuration.UseSuperCompactLanguageBar)
            {
                Configuration.UseSuperCompactLanguageBar = true;
                Configuration.Save();
            }

            return;
        }

        if (Configuration.UseSimpleChatMode ||
            Configuration.CompactSimpleChatMode ||
            Configuration.UseSuperCompactLanguageBar)
        {
            ApplyUltraCompactConfiguration();
            Configuration.Save();
        }
    }

    private void NormalizeLegacyConfiguration()
    {
        var changed = Configuration.ApplyCompactDefaults();

        if (Configuration.Version < 2)
        {
            if (!Configuration.PluginEnabled && Configuration.TranslateIncoming)
            {
                Configuration.PluginEnabled = true;
                changed = true;
                Log.Information("[DhogGPT] Migrated legacy config: restored PluginEnabled because incoming translation was already configured on.");
            }

            Configuration.Version = 2;
            changed = true;
        }

        if (changed)
            Configuration.Save();
    }

    private void ApplyUltraCompactConfiguration()
    {
        Configuration.UseSimpleChatMode = true;
        Configuration.CompactSimpleChatMode = true;
        Configuration.UseSuperCompactLanguageBar = true;
    }

    private void ApplyRegularModeConfiguration()
    {
        Configuration.UseSimpleChatMode = false;
        Configuration.CompactSimpleChatMode = false;
        Configuration.UseSuperCompactLanguageBar = false;
    }

    private void OnCommand(string command, string arguments)
    {
        var trimmed = arguments.Trim();
        if (trimmed.Equals("dtron", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("dtroff", StringComparison.OrdinalIgnoreCase))
        {
            Configuration.DtrBarEnabled = trimmed.Equals("dtron", StringComparison.OrdinalIgnoreCase);
            Configuration.Save();
            UpdateDtrBar();
            return;
        }
        if (trimmed.Equals("lock", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("unlock", StringComparison.OrdinalIgnoreCase))
        { Configuration.UiWindowsLocked = trimmed.Equals("lock", StringComparison.OrdinalIgnoreCase); Configuration.Save(); return; }
        if (trimmed.Equals("style", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("styling", StringComparison.OrdinalIgnoreCase))
        { ToggleUiStyling(); return; }
        if (trimmed.Equals("style on", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("styling on", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("style off", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("styling off", StringComparison.OrdinalIgnoreCase))
        { Configuration.UiStylingEnabled = trimmed.EndsWith(" on", StringComparison.OrdinalIgnoreCase); Configuration.Save(); return; }

        if (trimmed.Equals("config", StringComparison.OrdinalIgnoreCase))
        {
            ToggleConfigUi();
            return;
        }

        if (trimmed.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            var snapshot = SessionHealth.GetSnapshot();
            PrintStatus($"Queue={snapshot.QueueDepth}, success={snapshot.SuccessCount}, failure={snapshot.FailureCount}");
            return;
        }

        if (trimmed.Equals("ws", StringComparison.OrdinalIgnoreCase))
        {
            ResetCurrentWindowPositions();
            return;
        }

        if (trimmed.Equals("j", StringComparison.OrdinalIgnoreCase))
        {
            JumpMainWindowToRandomVisibleLocation();
            return;
        }

        if (trimmed.Equals("ultra", StringComparison.OrdinalIgnoreCase))
        {
            SetUltraCompactMode(!IsUltraCompactModeConfigured(), printStatus: true);
            return;
        }

        if (trimmed.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            SetPluginEnabled(true, printStatus: true);
            return;
        }

        if (trimmed.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            SetPluginEnabled(false, printStatus: true);
            return;
        }

        ToggleMainUi();
    }

    public bool TryGetCurrentCharacterStateKey(out string key)
    {
        var contentId = PlayerState.ContentId;
        if (contentId == 0)
        {
            key = string.Empty;
            return false;
        }

        key = contentId.ToString("X16");
        return true;
    }

    public bool TryGetSavedWindowPosition(bool settingsWindow, out SavedWindowPosition position)
    {
        if (TryGetCurrentCharacterStateKey(out var key) &&
            Configuration.CharacterWindowStates.TryGetValue(key, out var state))
        {
            position = settingsWindow ? state.SettingsWindow : state.MainWindow;
            return position.HasValue;
        }

        position = new SavedWindowPosition();
        return false;
    }

    public void SaveCurrentWindowPosition(bool settingsWindow, Vector2 position)
    {
        if (!TryGetCurrentCharacterStateKey(out var key))
            return;

        var state = GetOrCreateCharacterWindowState(key);
        var savedPosition = settingsWindow ? state.SettingsWindow : state.MainWindow;
        if (savedPosition.HasValue &&
            Vector2.DistanceSquared(savedPosition.ToVector2(), position) < 0.25f)
        {
            return;
        }

        savedPosition.Set(position);
        Configuration.Save();
    }

    public void ResetCurrentWindowPositions()
    {
        if (!TryGetCurrentCharacterStateKey(out var key))
        {
            PrintStatus("Window positions could not be reset because no character is active.");
            return;
        }

        var state = GetOrCreateCharacterWindowState(key);
        state.MainWindow.Reset();
        state.SettingsWindow.Reset();
        Configuration.Save();

        Log.Information($"[DhogGPT] ResetCurrentWindowPositions requested for character {key}: main=1,1 settings=1,1");
        mainWindow.ApplySavedPositionForCurrentCharacter();
        configWindow.ApplySavedPositionForCurrentCharacter();
        PrintStatus("Reset DhogGPT window positions to 1,1 for this character.");
    }

    public bool HasDetachedConversationWindows()
        => detachedConversationWindows.Count > 0;

    public bool ShouldWindowDisplayConversation(string windowId, bool isMasterWindow, string conversationKey)
    {
        if (!detachedConversationAssignments.TryGetValue(conversationKey, out var assignedWindowId))
            return isMasterWindow;

        return assignedWindowId.Equals(windowId, StringComparison.OrdinalIgnoreCase);
    }

    public bool CanSpawnDetachedConversationWindow(string conversationKey)
        => !detachedConversationAssignments.ContainsKey(conversationKey);

    public bool TrySpawnDetachedConversationWindow(string conversationKey, string conversationLabel)
    {
        if (string.IsNullOrWhiteSpace(conversationKey) ||
            detachedConversationAssignments.ContainsKey(conversationKey))
        {
            return false;
        }

        var windowNumber = nextDetachedWindowNumber++;
        var windowId = $"detached:{windowNumber}";
        var window = new MainWindow(
            this,
            LanguageRegistry,
            TranslationCoordinator,
            SessionHealth,
            ChatLogService,
            isMasterWindow: false,
            conversationWindowId: windowId,
            windowBadge: windowNumber.ToString());

        detachedConversationAssignments[conversationKey] = windowId;
        detachedConversationWindows[windowId] = window;
        WindowSystem.AddWindow(window);
        window.AttachDetachedConversation(conversationKey, conversationLabel);
        return true;
    }

    public void CloseDetachedConversationWindow(string windowId)
    {
        if (!detachedConversationWindows.Remove(windowId, out var window))
            return;

        var returnedConversationKeys = detachedConversationAssignments
            .Where(pair => pair.Value.Equals(windowId, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)
            .ToList();
        foreach (var conversationKey in returnedConversationKeys)
            detachedConversationAssignments.Remove(conversationKey);

        WindowSystem.RemoveWindow(window);
        appearanceTitleBars.Remove(window);
        window.Dispose();

        foreach (var conversationKey in returnedConversationKeys)
            mainWindow.ReturnDetachedConversationToPrimaryLists(conversationKey);
    }

    private void SetupDtrBar()
    {
        try
        {
            dtrEntry = DtrBar.Get(DisplayName);
            dtrEntry.OnClick = _ => OpenMainUi();
        }
        catch (Exception ex)
        {
            dtrEntry = null;
            Log.Error(ex, "[DhogGPT] Failed to setup DTR bar.");
        }
    }

    public void UpdateDtrBar()
    {
        using var text = uiText.Enter();
        if (dtrEntry == null)
        {
            SetupDtrBar();
            if (dtrEntry == null)
                return;
        }

        try
        {
            dtrEntry.Shown = Configuration.DtrBarEnabled;
            if (!Configuration.DtrBarEnabled)
                return;

            var glyph = Configuration.PluginEnabled ? Configuration.DtrIconEnabled : Configuration.DtrIconDisabled;
            // Game-owned DTR text cannot use the ImGui shaper.
            var state = uiText.Language == "hi" ? (Configuration.PluginEnabled ? "On" : "Off") : UiText.T(Configuration.PluginEnabled ? "On" : "Off");

            dtrEntry.Text = Configuration.DtrBarMode switch
            {
                1 => new SeString(new TextPayload($"{glyph} DGPT")),
                2 => new SeString(new TextPayload(glyph)),
                _ => new SeString(new TextPayload($"DGPT: {state}")),
            };
            dtrEntry.Tooltip = new SeString(new TextPayload(uiText.Language == "hi"
                ? $"DhogGPT {state}. Click to open the main window."
                : UiText.F("DhogGPT {0}. Click to open the main window.", state)));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[DhogGPT] Failed to update DTR bar.");
        }
    }

    private void OnContextMenuOpened(IMenuOpenedArgs args)
    {
        if (args.MenuType != ContextMenuType.Default)
            return;

        if (args.Target is not MenuTargetDefault target)
            return;

        var targetName = target.TargetName?.Trim() ?? string.Empty;
        var worldName = target.TargetHomeWorld.Value.Name.ToString();
        if (!ChatChannelMapper.TryNormalizeDirectMessageIdentity(
                ChatChannelMapper.BuildDirectMessageIdentity(targetName, worldName),
                out var normalizedIdentity,
                out _))
        {
            return;
        }

        args.AddMenuItem(new MenuItem
        {
            Name = new SeString(new TextPayload(GetDirectMessageMenuLabel())),
            PrefixChar = 'D',
            OnClicked = _args =>
            {
                _ = Framework.RunOnFrameworkThread(() =>
                {
                    mainWindow.OpenDirectMessageConversation(normalizedIdentity);
                });
            },
        });
    }

    private string GetDirectMessageMenuLabel()
    {
        using var text = uiText.Enter();
        return uiText.Language == "hi" ? "DhogGPT: Open DM" : UiText.T("DhogGPT: Open DM");
    }

    private void InitializeConversationVisibilityDefaults()
    {
        var changed = false;

        if (!Configuration.HasInitializedEchoChannelVisibility)
        {
            changed |= EnsureHiddenConversation("channel:ECHO");
            Configuration.HasInitializedEchoChannelVisibility = true;
        }

        if (!Configuration.HasInitializedSupplementalChannelVisibility)
        {
            changed |= EnsureHiddenConversation("channel:PROGRESS");
            changed |= EnsureHiddenConversation("channel:COMBAT");
            Configuration.HasInitializedSupplementalChannelVisibility = true;
        }

        if (changed)
            Configuration.Save();
    }

    private bool EnsureHiddenConversation(string conversationKey)
    {
        if (Configuration.HiddenGeneralConversationKeys.Any(hidden =>
                string.Equals(hidden, conversationKey, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        Configuration.HiddenGeneralConversationKeys.Add(conversationKey);
        return true;
    }

    private CharacterWindowState GetOrCreateCharacterWindowState(string key)
    {
        if (Configuration.CharacterWindowStates.TryGetValue(key, out var existingState))
            return existingState;

        var state = new CharacterWindowState();
        Configuration.CharacterWindowStates[key] = state;
        return state;
    }

    private void OnLogin()
    {
        restoreLoginWindowStateWhenCharacterReady = false;
        pendingLoginWindowRestore = true;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        HandleUltraCompactFocusHotkeys();

        if (restoreLoginWindowStateWhenCharacterReady &&
            PlayerState.ContentId != 0 &&
            ObjectTable.LocalPlayer != null)
        {
            restoreLoginWindowStateWhenCharacterReady = false;
            pendingLoginWindowRestore = true;
        }

        if (!pendingLoginWindowRestore || PlayerState.ContentId == 0 || ObjectTable.LocalPlayer == null)
            return;

        pendingLoginWindowRestore = false;
        mainWindow.ApplySavedPositionForCurrentCharacter();
        configWindow.ApplySavedPositionForCurrentCharacter();
        if (Configuration.OpenMainWindowOnCharacterLogin || IsUltraCompactModeConfigured())
            mainWindow.IsOpen = true;
    }

    private void HandleUltraCompactFocusHotkeys()
    {
        var oemSlashDown = KeyState[VirtualKey.OEM_2];
        var divideSlashDown = KeyState[VirtualKey.DIVIDE];
        var slashDown = oemSlashDown || divideSlashDown;
        var enterDown = KeyState[VirtualKey.RETURN];
        var slashPressed = slashDown && !wasUltraCompactSlashDown;
        var enterPressed = enterDown && !wasUltraCompactEnterDown;

        wasUltraCompactSlashDown = slashDown;
        wasUltraCompactEnterDown = enterDown;

        if (!slashPressed && !enterPressed)
            return;

        var hotkeyName = slashPressed
            ? divideSlashDown && !oemSlashDown ? "NumpadSlash" : "Slash"
            : "Enter";

        if (!ShouldCaptureUltraCompactFocusHotkeys())
        {
            LogUltraCompactHotkeyAttempt(hotkeyName, captured: false);
            return;
        }

        if (slashPressed && Configuration.FocusUltraCompactOnSlash)
        {
            KeyState[VirtualKey.OEM_2] = false;
            KeyState[VirtualKey.DIVIDE] = false;
            mainWindow.OpenComposerFromHotkey(seedSlash: true);
            LogUltraCompactHotkeyAttempt(hotkeyName, captured: true);
            return;
        }

        if (enterPressed && Configuration.FocusUltraCompactOnEnter)
        {
            KeyState[VirtualKey.RETURN] = false;
            mainWindow.OpenComposerFromHotkey(seedSlash: false);
            LogUltraCompactHotkeyAttempt(hotkeyName, captured: true);
            return;
        }

        LogUltraCompactHotkeyAttempt(hotkeyName, captured: false);
    }

    private bool ShouldCaptureUltraCompactFocusHotkeys()
    {
        if (!IsUltraCompactModeConfigured() ||
            !mainWindow.IsOpen ||
            HasDetachedConversationWindows() ||
            configWindow.IsFocused ||
            firstUseGuideWindow.IsFocused ||
            PlayerState.ContentId == 0 ||
            ObjectTable.LocalPlayer == null ||
            !mainWindow.ShouldAllowUltraCompactFocusHotkeyCapture())
        {
            return false;
        }

        if (KeyState[VirtualKey.SHIFT] || KeyState[VirtualKey.CONTROL] || KeyState[VirtualKey.MENU])
            return false;

        return true;
    }

    private void LogUltraCompactHotkeyAttempt(string hotkeyName, bool captured)
    {
        var hasAnyWindowSystemFocus = Dalamud.Interface.Windowing.WindowSystem.HasAnyWindowSystemFocus;
        var focusedNamespace = Dalamud.Interface.Windowing.WindowSystem.FocusedWindowSystemNamespace ?? "<null>";
        var contentReady = PlayerState.ContentId != 0;
        var localPlayerReady = ObjectTable.LocalPlayer != null;
        const string capturePolicy = "IgnoreForeignWindowSystemFocus";

        Log.Information(
            $"[DhogGPT] Ultra compact hotkey {(captured ? "accepted" : "blocked")}: " +
            $"key={hotkeyName}, " +
            $"slashEnabled={Configuration.FocusUltraCompactOnSlash}, " +
            $"enterEnabled={Configuration.FocusUltraCompactOnEnter}, " +
            $"suppressVanilla={Configuration.SuppressVanillaChatWindow}, " +
            $"simpleMode={Configuration.UseSimpleChatMode}, " +
            $"compactMode={Configuration.CompactSimpleChatMode}, " +
            $"mainOpen={mainWindow.IsOpen}, " +
            $"detachedWindowsOpen={detachedConversationWindows.Count}, " +
            $"configFocused={configWindow.IsFocused}, " +
            $"guideFocused={firstUseGuideWindow.IsFocused}, " +
            $"contentReady={contentReady}, " +
            $"localPlayerReady={localPlayerReady}, " +
            $"shift={KeyState[VirtualKey.SHIFT]}, " +
            $"ctrl={KeyState[VirtualKey.CONTROL]}, " +
            $"alt={KeyState[VirtualKey.MENU]}, " +
            $"hasAnyWindowSystemFocus={hasAnyWindowSystemFocus}, " +
            $"focusedNamespace={focusedNamespace}, " +
            $"capturePolicy={capturePolicy}, " +
            $"mainWindowState={mainWindow.DescribeUltraCompactFocusHotkeyState()}");
    }
    internal void ApplyWindowOpacity(MaterialWindowOpacity opacity, string name)
    {
        opacity.Apply(name, float.IsFinite(Configuration.FocusedWindowOpacity) ? Math.Clamp(Configuration.FocusedWindowOpacity, .1f, 1f) : 1, Configuration.UiTransparencyEnabled,
            Configuration.UiAutoFade, float.IsFinite(Configuration.BackgroundWindowOpacity) ? Math.Clamp(Configuration.BackgroundWindowOpacity, .1f, 1f) : .5f,
            float.IsFinite(Configuration.UiUnfocusedDelaySeconds) ? Math.Max(0, Configuration.UiUnfocusedDelaySeconds) : 10);
    }

    internal void DrawWindowAppearance()
    {
        DrawUiWindowControls();
        var showTitlebarStatus = Configuration.UiShowTitlebarStatus;
        if (UiGui.Checkbox(UiText.T("Show titlebar status") + "###UiShowTitlebarStatus", ref showTitlebarStatus))
        { Configuration.UiShowTitlebarStatus = showTitlebarStatus; Configuration.Save(); }
        var detailedTitlebarStatus = Configuration.UiDetailedTitlebarStatus;
        if (UiGui.Checkbox(UiText.T("Detailed titlebar status") + "###UiDetailedTitlebarStatus", ref detailedTitlebarStatus))
        { Configuration.UiDetailedTitlebarStatus = detailedTitlebarStatus; Configuration.Save(); }
        UiGui.TextUnformatted("Window appearance");
        DrawUiAppearance();
        DrawUiCompact();
        var sounds = !Configuration.UiSoundsMuted;
        if (UiGui.Checkbox("UI sounds", ref sounds)) SetUiSoundsMuted(!sounds);
        UiGui.TextDisabled("Optional LCARS interface tones. Muted by default.");
        if (uiSounds?.Error is not null) UiGui.TextDisabled("Audio output is unavailable.");
        var config = Configuration;
        var changed = false;
        var compactVisibleOnMainWindow = config.UiCompactVisibleOnMainWindow;
        if (UiGui.Checkbox(UiText.T("Compact visible on main window") + "###UiCompactVisibleOnMainWindowSettings", ref compactVisibleOnMainWindow))
        { config.UiCompactVisibleOnMainWindow = compactVisibleOnMainWindow; changed = true; }
        var transparencyVisibleOnMainWindow = config.UiTransparencyVisibleOnMainWindow;
        if (UiGui.Checkbox(UiText.T("Transparency visible on main window") + "###UiTransparencyVisibleOnMainWindowSettings", ref transparencyVisibleOnMainWindow))
        { config.UiTransparencyVisibleOnMainWindow = transparencyVisibleOnMainWindow; changed = true; }
        var languageVisibleOnMainWindow = config.UiLanguageVisibleOnMainWindow;
        if (UiGui.Checkbox(UiText.T("Language visible on main window") + "###UiLanguageVisibleOnMainWindowSettings", ref languageVisibleOnMainWindow))
        { config.UiLanguageVisibleOnMainWindow = languageVisibleOnMainWindow; changed = true; }
        if (changed) config.Save();
        DrawTransparencySettings();
    }

    private void PrepareAppearanceTitleBars(Dalamud.Interface.Windowing.WindowSystem windows)
    {
        foreach (var window in windows.Windows.OfType<Dalamud.Interface.Windowing.Window>())
        {
            if ((window.Flags & ImGuiWindowFlags.NoTitleBar) != 0) continue;
            window.AllowBackgroundBlur = false;
            if (!appearanceTitleBars.ContainsKey(window))
            {
                appearanceTitleBars.Add(window, AethertekUI.Dalamud.MaterialAppearanceTitleBar.Register(window,
                    () => new(UiText.T("UI language"), UiText.T("Compact mode"), UiText.T("Transparency"), UiText.T("Color")),
                    DrawUiLanguage,
                    () => { Configuration.UiCompact = !Configuration.UiCompact; Configuration.Save(); },
                    DrawTransparencySettings, DrawTitleBarColour,
                    () => window is global::DhogGPT.Windows.MainWindow
                        ? new(Configuration.UiLanguageVisibleOnMainWindow, Configuration.UiCompactVisibleOnMainWindow,
                            Configuration.UiTransparencyVisibleOnMainWindow, true)
                        : new(true, true, true, true)));
                appearanceTitleBars[window].RegisterWindowControls(ToggleUiStyling,
                    () => UiText.T(Configuration.UiStylingEnabled ? "Use native UI" : "Use styled UI"),
                    ToggleWindowLock, () => UiText.T(Configuration.UiWindowsLocked ? "Unlock windows" : "Lock windows"));
            }
            appearanceTitleBars[window].SetLcarsIcons(Configuration.UiStylingEnabled && uiTheme.IsLcars);
            appearanceTitleBars[window].RefreshVisibility();
            if (!soundTitleBars.TryGetValue(window, out var speaker))
            {
                speaker = new()
                {
                    Priority = window.TitleBarButtons.Count == 0 ? -1 : window.TitleBarButtons.Min(button => button.Priority) - 1,
                    IconOffset = new(2, 1),
                    Click = button => { if (button == ImGuiMouseButton.Left) SetUiSoundsMuted(!Configuration.UiSoundsMuted); },
                    ShowTooltip = () => MaterialText.SetTooltip(UiText.T("UI sounds") + "\n" + UiText.T(Configuration.UiSoundsMuted ? "Off" : "On")),
                };
                soundTitleBars.Add(window, speaker);
                window.TitleBarButtons.Add(speaker);
            }
            speaker.Icon = Configuration.UiSoundsMuted ? Dalamud.Interface.FontAwesomeIcon.VolumeMute : Dalamud.Interface.FontAwesomeIcon.VolumeUp;
        }
    }

    internal void DrawAppearanceTitleBarPopups(Dalamud.Interface.Windowing.Window window, MaterialWindowOpacity opacity)
    {
        if (!appearanceTitleBars.TryGetValue(window, out var titlebar)) return;
        var native = ImGuiP.FindWindowByName(window.WindowName);
        if (backgroundGlass != null) backgroundGlass.Opacity = !Configuration.UiTransparencyEnabled ? 1
            : !native.IsNull && native.Appearing
                ? float.IsFinite(Configuration.FocusedWindowOpacity) ? Math.Clamp(Configuration.FocusedWindowOpacity, .1f, 1f) : 1
                : opacity.CurrentOpacity;
        titlebar.DrawPopups();
    }

    private void DrawTitleBarColour()
    {
        var contrast = Configuration.UiHighlightContrastPercent;
        MaterialText.Text(UiText.T("Highlight contrast"), System.Math.Max(1f, ImGui.GetContentRegionAvail().X));
        ImGui.SetNextItemWidth(MaterialLayout.FitNextItemWidth(280 * MaterialTheme.Metrics.Scale, 120 * MaterialTheme.Metrics.Scale));
        var changed = false;
        using (var field = MaterialSkin.NativeFieldStyle())
        {
            if (ImGui.SliderInt("##UiHighlightContrastPercent", ref contrast, 0, 100, "%d%%", ImGuiSliderFlags.AlwaysClamp))
                Configuration.UiHighlightContrastPercent = contrast;
            changed = ImGui.IsItemDeactivatedAfterEdit();
        }
        MaterialText.Text(UiText.T("Makes controls and selection states more distinct."), System.Math.Max(1f, ImGui.GetContentRegionAvail().X));
        ImGui.Spacing();
        changed |= MaterialAppearanceSelector.DrawColors("appearance", ref colorDraft, ref uiAccentDraft,
                new(UiText.T("Color"), UiText.T("Language"), UiText.T("Teal"), UiText.T("Blue"), UiText.T("Pink"), UiText.T("Custom RGB")),
                new(UiText.T("Auto"), UiText.T("Picker"), UiText.T("Default"), UiText.T("Background, controls and text follow your theme."),
                    UiText.T("Theme colour"), UiText.T("Choose each colour independently."), UiText.T("Background"), UiText.T("Controls"),
                    UiText.T("Text"), UiText.T("Aa  Preview text"), UiText.T("Control"),
                    UiText.T("Switch to Picker to set each colour yourself."), UiText.T("Switch back to Auto to use the automatic theme."))
                {
                    Lcars = UiText.T("LCARS"), LcarsHelp = UiText.T("Choose each colour independently."),
                    LcarsBar1 = UiText.T("LCARS bar 1"), LcarsBar2 = UiText.T("LCARS bar 2"), LcarsBar3 = UiText.T("LCARS bar 3"),
                    Glassmorphism = UiText.T("Glassmorphism"), Spatial = UiText.T("Spatial"), Cyberpunk = UiText.T("Cyberpunk"),
                    Reset = UiText.T("Reset"), ResetColors = UiText.T("Reset colours"),
                    Animation = UiText.T("Animation"), AnimationSpeed = UiText.T("Animation speed (0.1–10x; default 1x)"),
                    BackgroundMode = UiText.T("Background mode"), Waves = UiText.T("Waves"), Lights = UiText.T("Lights"), Image = UiText.T("Image"),
                    LightEffect = UiText.T("Light effect"), AmbientGlows = UiText.T("Ambient glows"), SweepingBeams = UiText.T("Sweeping beams"), PointerGlow = UiText.T("Mouse-following glow"),
                    ImageFile = UiText.T("Image file"), BrowseImage = UiText.T("Browse..."), LoadImage = UiText.T("Load image"), ImageHelp = UiText.T("The image fills the window. Blur (%) applies to the image."),
                    LightColors = UiText.T("Light colours"), GlassLight1 = UiText.T("Light colour 1"), GlassLight2 = UiText.T("Light colour 2"), GlassLight3 = UiText.T("Light colour 3"), ResetLightColors = UiText.T("Reset light colours"),
                    BackgroundBlur = UiText.T("Background blur"), BlurPercent = UiText.T("Blur (%)"),
                    WaveColors = UiText.T("Wave colours"), GlassWave1 = UiText.T("Wave colour 1"),
                    GlassWave2 = UiText.T("Wave colour 2"), GlassWave3 = UiText.T("Wave colour 3"), ResetWaveColors = UiText.T("Reset wave colours"),
                },
                new MaterialColorSettings(), MaterialColorSettings.Rgb(0x5551FF), BrowseBackgroundImage,
                Configuration.UiCompact ? 298 : 316);
        ImGui.PushID("ColourBackdrop");
        try { DrawGlassStatusAndScreenshots(); }
        finally { ImGui.PopID(); }
        if (!changed) return;
        Configuration.UiColors = colorDraft;
        Configuration.UiAccentRgb = MaterialColorSettings.ToRgb(uiAccentDraft);
        Configuration.Save();
    }

    private void DrawTransparencySettings()
    {
        DrawBackgroundSettings();
        var config = Configuration;
        var changed = false;
        var transparencyEnabled = config.UiTransparencyEnabled;
        if (UiGui.Checkbox(UiText.T("Transparency") + "###UiTransparencyEnabledSettings", ref transparencyEnabled))
        { config.UiTransparencyEnabled = transparencyEnabled; changed = true; }
        var autoFade = config.UiAutoFade;
        if (UiGui.Checkbox(UiText.T("Auto-fade when unfocused") + "###UiAutoFadeSettings", ref autoFade))
        { config.UiAutoFade = autoFade; changed = true; }
        ImGui.BeginDisabled(!transparencyEnabled);
        var opacity = Math.Clamp((int)MathF.Round(config.FocusedWindowOpacity * 100), 10, 100);
        ImGui.SetNextItemWidth(180 * MaterialTheme.Metrics.Scale);
        if (UiGui.SliderInt(UiText.T("Opacity (%)") + "###FocusedWindowOpacitySettings", ref opacity, 10, 100, "%d%%", ImGuiSliderFlags.AlwaysClamp))
        { config.FocusedWindowOpacity = opacity / 100f; changed = true; }
        var fadedOpacity = Math.Clamp((int)MathF.Round(config.BackgroundWindowOpacity * 100), 10, 100);
        ImGui.SetNextItemWidth(180 * MaterialTheme.Metrics.Scale);
        if (UiGui.SliderInt(UiText.T("Unfocused opacity (%)") + "###BackgroundWindowOpacitySettings", ref fadedOpacity, 10, 100, "%d%%", ImGuiSliderFlags.AlwaysClamp))
        { config.BackgroundWindowOpacity = fadedOpacity / 100f; changed = true; }
        ImGui.BeginDisabled(!autoFade);
        var delay = float.IsFinite(config.UiUnfocusedDelaySeconds) ? Math.Max(0, config.UiUnfocusedDelaySeconds) : 10;
        ImGui.SetNextItemWidth(180 * MaterialTheme.Metrics.Scale);
        if (UiGui.InputFloat(UiText.T("Unfocused delay (seconds)") + "###UiUnfocusedDelaySecondsSettings", ref delay))
        { delay = float.IsFinite(delay) ? Math.Max(0, delay) : 10; config.UiUnfocusedDelaySeconds = delay; changed = true; }
        ImGui.EndDisabled();
        ImGui.EndDisabled();
        if (changed) config.Save();
    }

    internal void DrawTransparency()
    {
        var enabled = Configuration.UiTransparencyEnabled;
        if (UiGui.Checkbox(UiText.T("Transparency") + "###UiTransparencyHeader", ref enabled))
        { Configuration.UiTransparencyEnabled = enabled; Configuration.Save(); }
    }

}
