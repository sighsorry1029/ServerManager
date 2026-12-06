using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using ServerManager.Events;
using Steamworks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ServerManager;

// Only player-facing presentation uses localization. Diagnostics remain English.
internal static class PlayerConnectionMessages
{
    internal static string ExceptionKey(Exception exception) => exception switch
    {
        CharacterProtocolException protocol when protocol.PlayerMessageKey.Length != 0 => protocol.PlayerMessageKey,
        CharacterStorageException storage when storage.PlayerMessageKey.Length != 0 => storage.PlayerMessageKey,
        _ => "sm_character_apply_failed"
    };

    internal static string[] ExceptionArguments(Exception exception) => exception switch
    {
        CharacterProtocolException protocol => protocol.PlayerMessageArguments,
        CharacterStorageException storage => storage.PlayerMessageArguments,
        _ => Array.Empty<string>()
    };

    internal static string FromException(Exception exception) =>
        PlayerLocalizer.Text(ExceptionKey(exception), ExceptionArguments(exception));

    internal static string FromRejection(ProtocolRejection rejection)
    {
        // Never trust a remote diagnostic or message key to reveal detection details.
        if (rejection.Code == ProtocolRejectCode.CheatDetected ||
            rejection.Code == ProtocolRejectCode.DetectionProtocolViolation)
            return PlayerLocalizer.Text("sm_security_ended");

        string key = rejection.PlayerMessageKey;
        string[] arguments = rejection.PlayerMessageArguments;
        if (key == ProtocolPacketCodec.ModDetailsKey && arguments.Length == 1)
            return ModMismatchDetails.Format(arguments[0], PluginManifestScanner.InstalledVersion, PlayerLocalizer.Text);
        if (key == "sm_mod_mismatch" && arguments.Length == 3)
        {
            StringBuilder text = new(PlayerLocalizer.Text("sm_mod_mismatch"));
            string[] headings = { "sm_mod_install", "sm_mod_remove", "sm_mod_update" };
            bool hasActions = false;
            for (int index = 0; index < arguments.Length; ++index)
            {
                if (arguments[index].Length == 0) continue;
                text.Append('\n').Append(PlayerLocalizer.Text(headings[index], arguments[index]));
                hasActions = true;
            }
            text.Append('\n').Append(PlayerLocalizer.Text(hasActions ? "sm_mod_restart" : "sm_mod_report_invalid"));
            return text.ToString();
        }
        if (PlayerLocalizer.IsKnownMessage(key, arguments.Length))
            return PlayerLocalizer.Text(key, arguments);

        key = rejection.Code switch
        {
            ProtocolRejectCode.ProtocolVersionMismatch => "sm_version_mismatch",
            ProtocolRejectCode.ManifestRejected or ProtocolRejectCode.ManifestValidatorFailed => "sm_mod_report_invalid",
            ProtocolRejectCode.DuplicateConnection => "sm_duplicate_connection",
            ProtocolRejectCode.PeerIdentityUnavailable or ProtocolRejectCode.PeerInfoAuthenticationIncomplete => "sm_auth_failed",
            ProtocolRejectCode.ClientCharacterRejected => "sm_fresh_character_required",
            _ when (int)rejection.Code >= 1500 && (int)rejection.Code < 1700 => "sm_character_apply_failed",
            _ => "sm_connection_failed"
        };
        return PlayerLocalizer.Text(key);
    }
}

internal static class ConnectionErrorPanelPresentation
{
    internal const float PreferredPanelWidth = 675f;
    internal const float DetailedPanelWidth = 800f;
    internal const float VerticalChromeHeight = 120f;
    internal const float ScreenMargin = 40f;
    internal const float MinimumFontSize = 15f;
    internal const float MaximumFontSize = 25f;

    // These are temporary overrides of a vanilla modal, not a replacement UI.
    // In particular, the original wooden image and OK action remain untouched.
    private sealed class RectState
    {
        internal RectState(RectTransform rect)
        {
            Rect = rect;
            Parent = rect.parent;
            SiblingIndex = rect.GetSiblingIndex();
            AnchorMin = rect.anchorMin;
            AnchorMax = rect.anchorMax;
            Pivot = rect.pivot;
            SizeDelta = rect.sizeDelta;
            Position = rect.anchoredPosition3D;
            Scale = rect.localScale;
            Rotation = rect.localRotation;
        }

        internal RectTransform Rect { get; }
        internal Transform? Parent { get; }
        internal int SiblingIndex { get; }
        internal Vector2 AnchorMin { get; }
        internal Vector2 AnchorMax { get; }
        internal Vector2 Pivot { get; }
        internal Vector2 SizeDelta { get; }
        internal Vector3 Position { get; }
        internal Vector3 Scale { get; }
        internal Quaternion Rotation { get; }

        internal void Restore()
        {
            if (Rect == null) return;
            Rect.SetParent(Parent, false);
            Rect.SetSiblingIndex(SiblingIndex);
            Rect.anchorMin = AnchorMin;
            Rect.anchorMax = AnchorMax;
            Rect.pivot = Pivot;
            Rect.sizeDelta = SizeDelta;
            Rect.anchoredPosition3D = Position;
            Rect.localScale = Scale;
            Rect.localRotation = Rotation;
        }
    }

    private sealed class LayoutState
    {
        internal LayoutState(FejdStartup startup, TMP_Text text, RectTransform background, RectTransform okButton)
        {
            Startup = startup;
            Text = text;
            Background = background;
            OkButton = okButton;
            TextRect = new RectState(text.rectTransform);
            BackgroundRect = new RectState(background);
            OkButtonRect = new RectState(okButton);
            BackgroundSize = background.rect.size;
            OkButtonSize = okButton.rect.size;
            BaseText = text.text ?? string.Empty;
            FontSize = text.fontSize;
            FontSizeMin = text.fontSizeMin;
            FontSizeMax = text.fontSizeMax;
            EnableAutoSizing = text.enableAutoSizing;
            WrappingMode = text.textWrappingMode;
            OverflowMode = text.overflowMode;
            RichText = text.richText;
            Alignment = text.alignment;
            Margin = text.margin;
            PageToDisplay = text.pageToDisplay;
            FirstVisibleCharacter = text.firstVisibleCharacter;
            MaxVisibleCharacters = text.maxVisibleCharacters;
            MaxVisibleWords = text.maxVisibleWords;
            MaxVisibleLines = text.maxVisibleLines;
            UseMaxVisibleDescender = text.useMaxVisibleDescender;
            Localization? localization = Localization.instance;
            if (localization != null &&
                ClientMenuBranding.TryGetLocalizationTextMeshStrings(localization, out Dictionary<TMP_Text, string> cache) &&
                cache.TryGetValue(text, out string source))
                LocalizationSource = source;
        }

        internal FejdStartup Startup { get; }
        internal TMP_Text Text { get; }
        internal RectTransform Background { get; }
        internal RectTransform OkButton { get; }
        internal RectState TextRect { get; }
        internal RectState BackgroundRect { get; }
        internal RectState OkButtonRect { get; }
        internal Vector2 BackgroundSize { get; }
        internal Vector2 OkButtonSize { get; }
        internal string BaseText { get; }
        internal string? LocalizationSource { get; }
        internal string AppliedText { get; set; } = string.Empty;
        internal float FontSize { get; }
        internal float FontSizeMin { get; }
        internal float FontSizeMax { get; }
        internal bool EnableAutoSizing { get; }
        internal TextWrappingModes WrappingMode { get; }
        internal TextOverflowModes OverflowMode { get; }
        internal bool RichText { get; }
        internal TextAlignmentOptions Alignment { get; }
        internal Vector4 Margin { get; }
        internal int PageToDisplay { get; }
        internal int FirstVisibleCharacter { get; }
        internal int MaxVisibleCharacters { get; }
        internal int MaxVisibleWords { get; }
        internal int MaxVisibleLines { get; }
        internal bool UseMaxVisibleDescender { get; }
        internal Vector2 AvailableSize { get; set; }
        internal bool Detailed { get; set; }
        internal float Scale { get; set; }
        internal GameObject? Controls { get; set; }
        internal RectTransform Viewport { get; set; } = null!;
        internal Scrollbar? Bar { get; set; }
        internal RectTransform Track { get; set; } = null!;
        internal RectTransform Thumb { get; set; } = null!;
        internal int Line { get; set; }
        internal int LastLine { get; set; }
        internal int FirstCharacter { get; set; }
        internal float WheelRemainder;
    }

    private static LayoutState? _activeLayout;

    internal static string ComposeMessage(string? baseText, string? detail)
    {
        string first = baseText?.TrimEnd() ?? string.Empty;
        string second = detail?.Trim() ?? string.Empty;
        if (first.Length == 0) return second;
        if (second.Length == 0) return first;
        return first + "\n\n" + second;
    }

    internal static float CalculatePanelHeight(float originalHeight, float renderedTextHeight, float availableHeight)
    {
        float original = IsFiniteNonNegative(originalHeight) ? originalHeight : 0f;
        float rendered = IsFiniteNonNegative(renderedTextHeight) ? renderedTextHeight : 0f;
        float desired = Mathf.Max(original, rendered + VerticalChromeHeight);
        // A smaller window must also be allowed to shrink the original prefab.
        return IsFinite(availableHeight) && availableHeight > 0f
            ? Mathf.Min(desired, availableHeight)
            : desired;
    }

    // Stop at the first rendered line that exposes the end of the message.
    // Snapping only to real TMP lines also handles wrapping, blank lines and mixed fonts.
    internal static int LastTopLine(TMP_LineInfo[] lines, int count, float height)
    {
        if (count < 2) return 0;
        float bottom = lines[count - 1].descender;
        int line = count - 1;
        while (line > 0 && lines[line - 1].ascender - bottom <= height) --line;
        return line;
    }

    internal static void BeforeShow(FejdStartup startup) => RestoreActiveLayout();

    internal static void AfterShow(FejdStartup startup)
    {
        if (startup == null || startup.m_connectionFailedPanel == null ||
            !startup.m_connectionFailedPanel.activeSelf || startup.m_connectionFailedError == null ||
            string.IsNullOrWhiteSpace(ServerManagerPlugin.ConnectionError))
            return;

        string detail = ServerManagerPlugin.ConnectionError;
        try
        {
            TMP_Text text = startup.m_connectionFailedError;
            Transform? imageTransform = startup.m_connectionFailedPanel.transform.Find("Image");
            RectTransform? background = imageTransform?.GetComponent<RectTransform>();
            RectTransform? okButton = imageTransform?.Find("ButtonOk")?.GetComponent<RectTransform>();
            if (background == null || okButton == null)
                throw new InvalidOperationException("The vanilla connection-error Image/ButtonOk is unavailable.");

            LayoutState layout = new(startup, text, background, okButton);
            _activeLayout = layout;
            // FejdStartup re-localizes visible cached TMP labels every Update.
            // Detach only our temporary text, then restore its cache entry on close.
            Localization.instance?.RemoveTextFromCache(text);
            text.enableAutoSizing = false;
            text.fontSizeMin = MinimumFontSize;
            text.fontSizeMax = MaximumFontSize;
            text.fontSize = MaximumFontSize;
            text.textWrappingMode = TextWrappingModes.Normal;
            text.overflowMode = TextOverflowModes.Overflow;
            text.richText = false;
            text.margin = Vector4.zero;
            text.alignment = TextAlignmentOptions.TopLeft;
            text.firstVisibleCharacter = 0;
            text.maxVisibleCharacters = int.MaxValue;
            text.maxVisibleWords = int.MaxValue;
            text.maxVisibleLines = int.MaxValue;
            text.useMaxVisibleDescender = false;
            text.pageToDisplay = 1;
            layout.Detailed = detail.Length > 180 || detail.IndexOf('\n') != detail.LastIndexOf('\n');
            layout.AppliedText = ComposeMessage(layout.BaseText, detail);
            text.text = layout.AppliedText;
            Reflow(layout);
            // Consume only after the complete message has a usable presentation.
            ServerManagerPlugin.ConnectionError = string.Empty;
        }
        catch (Exception exception) when (!IntegrityCanonical.IsFatal(exception))
        {
            RestoreActiveLayout();
            ServerManagerPlugin.Log.LogWarning(
                "Could not lay out the ServerManager connection error panel: " + exception.Message);
        }
    }

    private static void Reflow(LayoutState layout)
    {
        TMP_Text text = layout.Text;
        Vector2 available = GetAvailableSize(layout);
        layout.AvailableSize = available;
        layout.Scale = CanvasScale(text);
        float targetWidth = layout.Detailed ? DetailedPanelWidth : PreferredPanelWidth;
        float width = Mathf.Min(Mathf.Max(layout.BackgroundSize.x, targetWidth), available.x);
        float padding = Mathf.Min(layout.Detailed ? 32f : 24f, width * 0.07f);
        float textWidth = Mathf.Max(1f, width - padding * 2f);
        text.fontSize = MaximumFontSize;
        float lineHeight = text.GetPreferredValues("Ag", textWidth, float.PositiveInfinity).y + 4f;
        if (lineHeight > available.y * 0.5f)
        {
            text.fontSize = Mathf.Max(1f, Mathf.Min(MinimumFontSize, MaximumFontSize * available.y * 0.5f / lineHeight));
            lineHeight = text.GetPreferredValues("Ag", textWidth, float.PositiveInfinity).y + 4f;
        }
        float chrome = Mathf.Min(VerticalChromeHeight, Mathf.Max(0f, available.y - lineHeight));
        float controlScale = chrome / VerticalChromeHeight;
        float contentHeight = text.GetPreferredValues(layout.AppliedText, textWidth, float.PositiveInfinity).y + 4f;
        float height = CalculatePanelHeight(layout.BackgroundSize.y, contentHeight, available.y);
        SetCenteredRect(layout.Background, width, height);

        if (layout.Controls == null) CreateViewport(layout);
        layout.Viewport.offsetMin = new Vector2(padding, 96f * controlScale);
        layout.Viewport.offsetMax = new Vector2(-padding, -24f * controlScale);
        RectTransform body = text.rectTransform;
        body.sizeDelta = new Vector2(0f, contentHeight);

        layout.OkButton.SetParent(layout.Background, false);
        float okWidth = Mathf.Min(Mathf.Max(100f, layout.OkButtonSize.x), width - padding * 2f);
        float okHeight = Mathf.Clamp(layout.OkButtonSize.y, 28f, 45f);
        SetBottomRect(layout.OkButton, new Vector2(okWidth, okHeight),
            new Vector2(0f, 40f * controlScale), controlScale);

        layout.Background.ForceUpdateRectTransforms();
        text.maxVisibleLines = int.MaxValue;
        text.ForceMeshUpdate(false, false);
        TMP_TextInfo info = text.textInfo;
        float visible = layout.Viewport.rect.height;
        layout.LastLine = LastTopLine(info.lineInfo, info.lineCount, visible - 4f);
        if (layout.LastLine > 0 && layout.Bar == null) CreateScrollbar(layout);
        if (layout.Bar != null)
        {
            layout.Bar.gameObject.SetActive(layout.LastLine > 0);
            RectTransform hit = (RectTransform)layout.Bar.transform;
            hit.offsetMin = new Vector2(-padding * 0.5f - 8f, layout.Viewport.offsetMin.y);
            hit.offsetMax = new Vector2(-padding * 0.5f + 8f, layout.Viewport.offsetMax.y);
            layout.Track.sizeDelta = layout.Thumb.sizeDelta = new Vector2(2f / layout.Scale, 0f);
            layout.Bar.size = Mathf.Clamp(visible / contentHeight, Mathf.Min(0.5f, 18f / visible), 0.99f);
        }
        int line = 0;
        while (line < layout.LastLine && info.lineInfo[line + 1].firstCharacterIndex <= layout.FirstCharacter) ++line;
        ScrollTo(layout, line);
    }

    private static float CanvasScale(TMP_Text text) =>
        text.canvas == null ? 1f : Mathf.Max(0.01f, text.canvas.scaleFactor);

    private static void SetCenteredRect(RectTransform rect, float width, float height)
    {
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition3D = Vector3.zero;
        rect.localScale = Vector3.one;
        rect.localRotation = Quaternion.identity;
        rect.sizeDelta = new Vector2(width, height);
    }

    private static void SetBottomRect(RectTransform rect, Vector2 size, Vector2 position, float scale)
    {
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0f);
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition3D = new Vector3(position.x, position.y, 0f);
        rect.localScale = Vector3.one * scale;
        rect.localRotation = Quaternion.identity;
        rect.sizeDelta = size;
    }

    private static void CreateViewport(LayoutState layout)
    {
        GameObject controls = new("ServerManagerNotice", typeof(RectTransform));
        layout.Controls = controls;
        RectTransform root = (RectTransform)controls.transform;
        root.SetParent(layout.Background, false);
        root.anchorMin = Vector2.zero;
        root.anchorMax = Vector2.one;
        root.offsetMin = root.offsetMax = Vector2.zero;

        GameObject viewport = new("TextViewport", typeof(RectTransform), typeof(RectMask2D));
        layout.Viewport = (RectTransform)viewport.transform;
        layout.Viewport.SetParent(root, false);
        layout.Viewport.anchorMin = Vector2.zero;
        layout.Viewport.anchorMax = Vector2.one;

        RectTransform body = layout.Text.rectTransform;
        body.SetParent(layout.Viewport, false);
        body.anchoredPosition3D = Vector3.zero;
        body.localScale = Vector3.one;
        body.localRotation = Quaternion.identity;
        body.anchorMin = Vector2.up;
        body.anchorMax = Vector2.one;
        body.pivot = new Vector2(0.5f, 1f);
    }

    private static RectTransform CreateStripe(Transform parent, Color color)
    {
        GameObject stripe = new("Stripe", typeof(RectTransform), typeof(Image));
        RectTransform rect = (RectTransform)stripe.transform;
        rect.SetParent(parent, false);
        rect.anchorMin = new Vector2(0.5f, 0f);
        rect.anchorMax = new Vector2(0.5f, 1f);
        Image image = stripe.GetComponent<Image>();
        image.color = color;
        image.raycastTarget = false;
        return rect;
    }

    private static void CreateScrollbar(LayoutState layout)
    {
        // The transparent hit area and draggable handle stay wide even though
        // the two visible stripes are only two screen pixels across.
        GameObject hit = new("ScrollHitArea", typeof(RectTransform), typeof(Image), typeof(Scrollbar));
        RectTransform rect = (RectTransform)hit.transform;
        rect.SetParent(layout.Controls!.transform, false);
        rect.anchorMin = Vector2.right;
        rect.anchorMax = Vector2.one;
        hit.GetComponent<Image>().color = Color.clear;
        layout.Track = CreateStripe(rect, new Color(1f, 0.83f, 0.51f, 0.18f));
        RectTransform handle = (RectTransform)new GameObject("Handle", typeof(RectTransform)).transform;
        handle.SetParent(rect, false);
        handle.anchorMin = Vector2.zero;
        handle.anchorMax = Vector2.one;
        handle.offsetMin = handle.offsetMax = Vector2.zero;
        layout.Thumb = CreateStripe(handle, new Color(1f, 0.72f, 0.27f, 1f));
        Scrollbar bar = hit.GetComponent<Scrollbar>();
        layout.Bar = bar;
        bar.navigation = new Navigation { mode = Navigation.Mode.None };
        bar.transition = Selectable.Transition.None;
        bar.direction = Scrollbar.Direction.TopToBottom;
        bar.handleRect = handle;
        bar.onValueChanged.AddListener(value => ScrollTo(layout, Mathf.RoundToInt(value * layout.LastLine)));
    }

    private static void ScrollTo(LayoutState layout, int line)
    {
        if (!ReferenceEquals(layout, _activeLayout) || layout.Text == null) return;
        TMP_TextInfo info = layout.Text.textInfo;
        layout.Line = Mathf.Clamp(line, 0, layout.LastLine);
        layout.FirstCharacter = info.lineCount == 0 ? 0 : info.lineInfo[layout.Line].firstCharacterIndex;
        float offset = layout.Line == 0 ? 0f : info.lineInfo[0].ascender - info.lineInfo[layout.Line].ascender;
        layout.Text.rectTransform.anchoredPosition = new Vector2(0f, offset - 2f);
        // Keep the next row out of the gap above OK, even with mixed font heights.
        int end = layout.Line + 1;
        float height = layout.Viewport.rect.height - 4f;
        while (end < info.lineCount &&
               info.lineInfo[layout.Line].ascender - info.lineInfo[end].descender <= height)
            ++end;
        layout.Text.maxVisibleLines = end < info.lineCount ? end : int.MaxValue;
        if (layout.Bar != null && layout.LastLine > 0)
            layout.Bar.SetValueWithoutNotify((float)layout.Line / layout.LastLine);
    }

    // Valheim scales a normalized wheel notch by 0.15. Accumulate fractional
    // trackpad input and preserve multiple notches received in a single frame.
    internal static int WheelLines(float wheel, ref float remainder)
    {
        remainder -= wheel / 0.15f;
        int lines = Mathf.RoundToInt(remainder);
        remainder -= lines;
        return lines;
    }

    internal static void Tick(FejdStartup startup)
    {
        LayoutState? layout = _activeLayout;
        if (layout == null || !ReferenceEquals(layout.Startup, startup)) return;
        if (startup.m_connectionFailedPanel == null || !startup.m_connectionFailedPanel.activeInHierarchy ||
            layout.Text == null || layout.Background == null || layout.OkButton == null)
        {
            RestoreActiveLayout();
            return;
        }
        try
        {
            if ((GetAvailableSize(layout) - layout.AvailableSize).sqrMagnitude > 0.25f ||
                !Mathf.Approximately(layout.Scale, CanvasScale(layout.Text)))
                Reflow(layout);
            if (layout.LastLine == 0) return;
            float wheel = ZInput.GetMouseScrollWheel();
            if (wheel != 0f)
            {
                Canvas? canvas = layout.Text.canvas?.rootCanvas;
                Camera? camera = canvas == null || canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
                if (RectTransformUtility.RectangleContainsScreenPoint(layout.Background, ZInput.pointerPosition, camera))
                    ScrollTo(layout, layout.Line + WheelLines(wheel, ref layout.WheelRemainder));
            }
            if (ZInput.GetKeyDown(KeyCode.PageDown, true) || ZInput.GetButtonDown("JoyRBumper"))
                ScrollTo(layout, layout.Line + Mathf.Max(1, layout.Text.textInfo.lineCount - layout.LastLine - 1));
            else if (ZInput.GetKeyDown(KeyCode.PageUp, true) || ZInput.GetButtonDown("JoyLBumper"))
                ScrollTo(layout, layout.Line - Mathf.Max(1, layout.Text.textInfo.lineCount - layout.LastLine - 1));
        }
        catch (Exception exception) when (!IntegrityCanonical.IsFatal(exception))
        {
            RestoreActiveLayout();
            ServerManagerPlugin.Log.LogWarning("Connection error panel update failed: " + exception.Message);
        }
    }

    internal static void BeforeStartupDestroyed(FejdStartup startup)
    {
        if (_activeLayout != null && ReferenceEquals(_activeLayout.Startup, startup)) RestoreActiveLayout();
    }

    internal static void AfterAcknowledged(FejdStartup startup)
    {
        if (_activeLayout != null && ReferenceEquals(_activeLayout.Startup, startup)) RestoreActiveLayout();
    }

    internal static void Shutdown() => RestoreActiveLayout();

    private static Vector2 GetAvailableSize(LayoutState layout)
    {
        RectTransform? parent = layout.Background.parent as RectTransform;
        Vector2 size = parent == null ? layout.BackgroundSize : parent.rect.size;
        if (!IsFinite(size.x) || size.x <= 0f) size.x = Mathf.Max(1f, layout.BackgroundSize.x);
        if (!IsFinite(size.y) || size.y <= 0f) size.y = Mathf.Max(1f, layout.BackgroundSize.y);
        // Reduce the margin, not the viewport bound, for very small windows.
        return new Vector2(
            size.x - Mathf.Min(ScreenMargin, size.x * 0.1f),
            size.y * 0.7f);
    }

    private static bool IsFiniteNonNegative(float value) => IsFinite(value) && value >= 0f;
    private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    private static void RestoreActiveLayout()
    {
        LayoutState? layout = _activeLayout;
        _activeLayout = null;
        if (layout == null) return;
        try
        {
            // Detach the borrowed label before destroying its temporary mask.
            layout.TextRect.Restore();
            if (layout.Controls != null)
            {
                layout.Controls.SetActive(false);
                UnityEngine.Object.Destroy(layout.Controls);
            }
            if (layout.Text != null)
            {
                if (string.Equals(layout.Text.text, layout.AppliedText, StringComparison.Ordinal))
                    layout.Text.text = layout.BaseText;
                layout.Text.fontSizeMin = layout.FontSizeMin;
                layout.Text.fontSizeMax = layout.FontSizeMax;
                layout.Text.enableAutoSizing = layout.EnableAutoSizing;
                layout.Text.fontSize = layout.FontSize;
                layout.Text.textWrappingMode = layout.WrappingMode;
                layout.Text.overflowMode = layout.OverflowMode;
                layout.Text.richText = layout.RichText;
                layout.Text.alignment = layout.Alignment;
                layout.Text.margin = layout.Margin;
                layout.Text.pageToDisplay = layout.PageToDisplay;
                layout.Text.firstVisibleCharacter = layout.FirstVisibleCharacter;
                layout.Text.maxVisibleCharacters = layout.MaxVisibleCharacters;
                layout.Text.maxVisibleWords = layout.MaxVisibleWords;
                layout.Text.maxVisibleLines = layout.MaxVisibleLines;
                layout.Text.useMaxVisibleDescender = layout.UseMaxVisibleDescender;
                if (layout.LocalizationSource != null && Localization.instance != null &&
                    ClientMenuBranding.TryGetLocalizationTextMeshStrings(Localization.instance, out Dictionary<TMP_Text, string> cache))
                    cache[layout.Text] = layout.LocalizationSource;
            }
            layout.OkButtonRect.Restore();
            layout.BackgroundRect.Restore();
        }
        catch (Exception exception) when (!IntegrityCanonical.IsFatal(exception))
        {
            ServerManagerPlugin.Log.LogDebug(
                "Connection error panel cleanup was already unavailable: " + exception.Message);
        }
    }
}

[HarmonyPatch(typeof(ZNet), "Start")]
internal static class SteamworksBackendStartupPatch
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(ZNet __instance)
    {
        return ServerManagerRuntime.BeforeNetworkStart(__instance);
    }
}

[HarmonyPatch(typeof(Game), "Start")]
internal static class LocalHostCharacterStartPatch
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(Game __instance)
    {
        ServerManagerRuntime.BeforeLocalHostGameplay(__instance);
    }
}

[HarmonyPatch(typeof(Game), "FixedUpdate")]
internal static class LocalHostCharacterSpawnGatePatch
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(Game __instance)
    {
        return ServerManagerRuntime.BeforeLocalHostGameplay(__instance);
    }
}

[HarmonyPatch(typeof(Game), "Shutdown", new[] { typeof(bool) })]
internal static class LocalHostCharacterShutdownPatch
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(ref bool __0)
    {
        ServerManagerRuntime.BeforeGameShutdown(ref __0);
    }
}

[HarmonyPatch(typeof(ZNet), nameof(ZNet.OpenServer))]
internal static class SteamworksServerListenerPatch
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(ZNet __instance)
    {
        return ServerManagerRuntime.BeforeServerOpen(__instance);
    }
}

[HarmonyPatch(typeof(ZNet), "OnNewConnection")]
internal static class NewConnectionPatch
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(ZNet __instance, ZNetPeer peer)
    {
        return ServerManagerRuntime.BeforeNewConnection(__instance, peer);
    }

    [HarmonyPriority(Priority.Last)]
    private static void Postfix(ZNet __instance, ZNetPeer peer)
    {
        ServerManagerRuntime.AfterNewConnection(__instance, peer);
    }
}

[HarmonyPatch(
    typeof(ZSteamMatchmaking),
    nameof(ZSteamMatchmaking.VerifySessionTicket),
    new[] { typeof(byte[]), typeof(CSteamID) })]
internal static class SteamTicketVerificationObservationPatch
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(CSteamID steamID)
    {
        // Observe only the connection-bound ID. Never parse/store the ticket
        // bytes and never call BeginAuthSession a second time.
        ServerManagerRuntime.BeforeVanillaSteamTicketVerification(steamID);
    }

    [HarmonyPriority(Priority.Last)]
    private static void Postfix(CSteamID steamID, bool __result)
    {
        ServerManagerRuntime.AfterVanillaSteamTicketVerification(
            steamID,
            __result);
    }

    private static Exception? Finalizer(
        CSteamID steamID,
        Exception? __exception)
    {
        if (__exception != null)
        {
            ServerManagerRuntime.AfterVanillaSteamTicketVerificationFaulted(
                steamID);
        }

        return __exception;
    }
}

[HarmonyPatch(
    typeof(ZNet),
    "SendPeerInfo",
    new[] { typeof(ZRpc), typeof(string) })]
internal static class ClientPeerInfoPatch
{
    private static bool Prefix(
        ZNet __instance,
        ZRpc rpc,
        string password)
    {
        return ServerManagerRuntime.BeforeClientSendPeerInfo(
            __instance,
            rpc,
            password);
    }
}

[HarmonyPatch(
    typeof(ZNet),
    "RPC_PeerInfo",
    new[] { typeof(ZRpc), typeof(ZPackage) })]
internal static class ServerPeerInfoPatch
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(
        ZNet __instance,
        ZRpc rpc,
        ZPackage pkg,
        out ServerManagerRuntime.PeerInfoPatchState __state)
    {
        return ServerManagerRuntime.BeforeServerPeerInfo(
            __instance,
            rpc,
            pkg,
            out __state);
    }

    private static void Postfix(
        ZNet __instance,
        ZRpc rpc,
        ServerManagerRuntime.PeerInfoPatchState? __state)
    {
        ServerManagerRuntime.AfterServerPeerInfo(
            __instance,
            rpc,
            __state);
    }

    private static Exception? Finalizer(
        ZNet __instance,
        ZRpc rpc,
        ServerManagerRuntime.PeerInfoPatchState? __state,
        Exception? __exception)
    {
        if (__exception == null)
        {
            return null;
        }

        Exception root =
            __exception is TargetInvocationException &&
            __exception.InnerException != null
                ? __exception.InnerException
                : __exception;
        bool expectedNetworkDecodeFailure =
            root is EndOfStreamException ||
            root is InvalidDataException ||
            root is DecoderFallbackException ||
            root is ArgumentOutOfRangeException ||
            root is IndexOutOfRangeException;

        if (__state?.IsServerPeerInfo == true &&
            expectedNetworkDecodeFailure &&
            !IntegrityCanonical.IsFatal(root))
        {
            ServerManagerRuntime.HandlePeerInfoException(
                __instance,
                rpc,
                __state,
                root);
            return null;
        }

        if (__state?.IsServerPeerInfo == true)
        {
            ServerManagerRuntime.AbortPeerInfoAuthentication(__state);
        }

        return __exception;
    }
}

[HarmonyPatch(
    typeof(Game),
    nameof(Game.SavePlayerProfile),
    new[] { typeof(bool), typeof(bool) })]
internal static class ManagedCharacterSavePatch
{
    private static bool Prefix(bool isFromRpc, out bool __state)
    {
        bool allowed = ServerManagerRuntime.AllowLocalHostSave();
        __state = allowed &&
            !SaveSystem.HasSessionFlag(SaveSystemSessionFlags.DontSaveCharacter) &&
            !(isFromRpc && ZNet.instance.HardSaveBlock());
        return allowed;
    }

    private static void Postfix(Game __instance, bool __state, bool __runOriginal)
    {
        // Harmony postfixes also run when another prefix skipped the original.
        if (__state && __runOriginal)
            ServerManagerRuntime.AfterGameSave(__instance);
    }
}

// Both chunked saves and new/legacy worlds reach this callback after generation.
// LoadWorld by itself is the chunked loader and never runs on a fresh world.
[HarmonyPatch(typeof(ZNet), "OnGenerationFinished")]
internal static class ServerEventWorldReadyPatch
{
    private static void Postfix(ZNet __instance, bool __runOriginal)
    {
        if (__runOriginal && ReferenceEquals(__instance, ZNet.instance) &&
            __instance.IsServer() && !ZNet.m_loadError)
            ServerEventRuntime.OnWorldReady();
    }
}

[HarmonyPatch(typeof(ZNet), "SaveWorld")]
internal static class ServerEventWorldSavePatch
{
    private static bool Prefix()
    {
        if (!ServerManagerRuntime.AllowLocalHostSave()) return false;
        try
        {
            ServerManagerRuntime.BeforeWorldSaveInvocation();
        }
        catch (Exception exception) when (
            !IntegrityCanonical.IsFatal(exception))
        {
            try
            {
                ServerManagerPlugin.Log.LogError(
                    "World-save observation initialization failed. The vanilla " +
                    "save will continue: " + exception);
            }
            catch (Exception loggingException) when (
                !IntegrityCanonical.IsFatal(loggingException))
            {
                // Observation and logging are both non-blocking for SaveWorld.
            }
        }
        return true;
    }

    private static Exception? Finalizer(Exception? __exception)
    {
        if (__exception != null)
        {
            try
            {
                ServerManagerRuntime.AfterWorldSaveInvocationFailed(__exception);
            }
            catch (Exception observationException) when (
                !IntegrityCanonical.IsFatal(observationException))
            {
                try
                {
                    ServerManagerPlugin.Log.LogError(
                        "World-save failure observation also failed: " +
                        observationException);
                }
                catch (Exception loggingException) when (
                    !IntegrityCanonical.IsFatal(loggingException))
                {
                    // Preserve Valheim's original exception.
                }
            }
        }

        return __exception;
    }

    /// <summary>
    /// SaveWorld joins its previous worker before it prepares the next ZDO
    /// snapshot. Observe precisely at that boundary, but never branch around
    /// or cancel Valheim's world save.
    /// </summary>
    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = new(instructions);
        MethodInfo? gate = AccessTools.Method(
            typeof(ServerManagerRuntime),
            nameof(ServerManagerRuntime.BeforeWorldSnapshotPrepared));
        if (gate == null)
        {
            throw new MissingMethodException(
                typeof(ServerManagerRuntime).FullName,
                nameof(ServerManagerRuntime.BeforeWorldSnapshotPrepared));
        }

        int prepareCallIndex = -1;
        int anchorCount = 0;
        for (int index = 0; index < code.Count; ++index)
        {
            if ((code[index].opcode == OpCodes.Call ||
                 code[index].opcode == OpCodes.Callvirt) &&
                code[index].operand is MethodInfo method &&
                method.DeclaringType == typeof(ZDOMan) &&
                string.Equals(
                    method.Name,
                    "PrepareSave",
                    StringComparison.Ordinal) &&
                method.GetParameters().Length == 0)
            {
                ++anchorCount;
                prepareCallIndex = index;
            }
        }

        int insertionIndex = prepareCallIndex - 2;
        if (anchorCount != 1 || insertionIndex < 0 ||
            code[insertionIndex].opcode != OpCodes.Ldarg_0 ||
            code[insertionIndex + 1].opcode != OpCodes.Ldfld ||
            code[insertionIndex + 1].operand is not FieldInfo zdoManField ||
            zdoManField.DeclaringType != typeof(ZNet) ||
            zdoManField.FieldType != typeof(ZDOMan))
        {
            throw new InvalidOperationException(
                "Could not locate the unique ZNet.SaveWorld boundary " +
                "immediately before ZDOMan.PrepareSave. Refusing to apply an " +
                "unsafe character-checkpoint observation patch.");
        }

        List<Label> incomingLabels =
            new List<Label>(code[insertionIndex].labels);
        List<ExceptionBlock> incomingBlocks =
            new List<ExceptionBlock>(code[insertionIndex].blocks);
        code[insertionIndex].labels.Clear();
        code[insertionIndex].blocks.Clear();
        CodeInstruction callGate = new CodeInstruction(OpCodes.Call, gate);
        callGate.labels.AddRange(incomingLabels);
        callGate.blocks.AddRange(incomingBlocks);
        code.Insert(insertionIndex, callGate);
        return code;
    }
}

[HarmonyPatch(typeof(ZNet), "SaveWorldThread")]
internal static class VerifiedWorldSaveWorkerPatch
{
    private static void Prefix()
    {
        try
        {
            ServerManagerRuntime.BeforeWorldSaveWorker();
        }
        catch (Exception exception) when (
            !IntegrityCanonical.IsFatal(exception))
        {
            TryLogObservationFailure(
                "World-save worker binding observation failed: " + exception);
        }
    }

    private static Exception? Finalizer(Exception? __exception)
    {
        try
        {
            ServerManagerRuntime.AfterWorldSaveWorker();
        }
        catch (Exception observationException) when (
            !IntegrityCanonical.IsFatal(observationException))
        {
            TryLogObservationFailure(
                "World-save worker completion observation failed: " +
                observationException);
        }

        return __exception;
    }

    private static void TryLogObservationFailure(string message)
    {
        try
        {
            ServerManagerPlugin.Log.LogError(message);
        }
        catch (Exception loggingException) when (
            !IntegrityCanonical.IsFatal(loggingException))
        {
            // Preserve the worker's original result and exception.
        }
    }

    /// <summary>
    /// Valheim catches SaveWorldThread exceptions internally, so a Harmony
    /// finalizer cannot distinguish normal completion from rollback. In 1.0.30
    /// auto-backup runs after EndSave(true), still inside the rollback boundary.
    /// </summary>
    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = new(instructions);
        MethodInfo endSave = ((Action<FileHelpers.FileSource, bool>)SaveSystem.EndSave).Method;
        MethodInfo recordOutcome = ((Action<bool>)ServerManagerRuntime.SetWorldSaveWorkerSuccess).Method;
        List<CodeInstruction> patched = new(code.Count + 4);
        int commits = 0, rollbacks = 0;
        for (int index = 0; index < code.Count; ++index)
        {
            CodeInstruction instruction = code[index];
            patched.Add(instruction);
            bool committed = index > 0 && code[index - 1].LoadsConstant(1L) && instruction.Calls(endSave);
            if (committed)
            {
                ++commits;
            }
            else if (commits == 1 && IsWorldSaveRollbackHandler(code, index, endSave))
            {
                ++rollbacks;
            }
            else
            {
                continue;
            }

            // Insert on fall-through only. Keep labels and EH boundaries on
            // the original instructions; the catch has already stored its exception.
            patched.Add(new CodeInstruction(committed ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
            patched.Add(new CodeInstruction(OpCodes.Call, recordOutcome));
        }

        if (commits != 1 || rollbacks != 1)
        {
            throw new InvalidOperationException(
                "ServerManager could not locate the verified Valheim world-save success seam " +
                "and rollback handler. Refusing to apply the checkpoint patch.");
        }
        return patched;
    }

    private static bool IsWorldSaveRollbackHandler(List<CodeInstruction> code, int start, MethodInfo endSave)
    {
        if (!code[start].IsStloc() || !code[start].blocks.Exists(block =>
                block.blockType == ExceptionBlockType.BeginCatchBlock && block.catchType == typeof(Exception)))
            return false;

        // Identify the handler by EndSave(false), not its log text. Revoke at
        // entry: even its logging or rollback I/O can throw before EndSave.
        for (int i = start + 1; i < code.Count && code[i].blocks.Count == 0; ++i)
            if (code[i].Calls(endSave) && code[i - 1].LoadsConstant(0L))
                return true;
        return false;
    }
}

[HarmonyPatch(typeof(Chat), "OnNewChatMessage")]
internal static class ServerEventChatPatch
{
    private static void Postfix(
        long senderID,
        Talker.Type type,
        UserInfo sender,
        string text)
    {
        if ((type == Talker.Type.Shout || type == Talker.Type.Normal ||
             type == Talker.Type.Whisper) && ZNet.instance != null &&
            senderID == ZNet.instance.LocalPlayerCharacterID.UserID)
        {
            ServerManagerRuntime.ReportLocalChat(type, text);
        }
    }
}

[HarmonyPatch(typeof(Player), "OnDeath")]
internal static class ServerEventPlayerDeathPatch
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(Player __instance)
    {
        ServerManagerRuntime.ReportLocalDeath(__instance);
    }
}

[HarmonyPatch(typeof(Character), "OnDeath")]
internal static class ServerEventBossDeathPatch
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(Character __instance)
    {
        ServerManagerRuntime.ReportLocalBossKill(__instance);
    }
}

[HarmonyPatch(
    typeof(Game),
    "ContinueLogout",
    new[]
    {
        typeof(bool),
        typeof(bool),
        typeof(bool)
    })]
internal static class ManagedCharacterLogoutDrainPatch
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(
        Game __instance,
        bool save,
        bool shouldExit,
        bool changeToStartScene)
    {
        return ServerManagerRuntime.BeforeContinueLogout(
            __instance,
            save,
            shouldExit,
            changeToStartScene);
    }
}

[HarmonyPatch(typeof(Inventory), "Changed")]
internal static class ManagedCharacterInventoryDirtyPatch
{
    private static void Postfix(Inventory __instance)
    {
        ServerManagerRuntime.AfterInventoryChanged(__instance);
    }
}

[HarmonyPatch]
internal static class MaximumDamageLimitPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        Type[] damageTargets =
        {
            typeof(Character),
            typeof(WearNTear),
            typeof(MineRock5),
            typeof(Destructible),
            typeof(TreeLog),
            typeof(TreeBase)
        };

        foreach (Type target in damageTargets)
        {
            MethodInfo? method = AccessTools.Method(
                target,
                "Damage",
                new[] { typeof(HitData) });
            if (method == null)
            {
                throw new MissingMethodException(
                    target.FullName,
                    "Damage(HitData)");
            }

            yield return method;
        }
    }

    // Inspect the HitData after ordinary high-priority compatibility prefixes
    // have adjusted it, but before the vanilla method serializes RPC_Damage.
    [HarmonyPriority(Priority.Last)]
    private static bool Prefix(object __instance, HitData __0)
    {
        return ServerManagerRuntime.BeforeLocalPlayerDamage(__instance, __0);
    }
}

[HarmonyPatch(
    typeof(ZRoutedRpc),
    "RPC_RoutedRPC",
    new[] { typeof(ZRpc), typeof(ZPackage) })]
internal static class ServerRoutedDamageLimitPatch
{
    [HarmonyPriority(Priority.First)]
    private static bool Prefix(ZRpc rpc, ZPackage pkg)
    {
        return ServerManagerRuntime.BeforeServerRoutedRpcDamage(rpc, pkg);
    }
}

[HarmonyPatch(typeof(Player), nameof(Player.Save), new[] { typeof(ZPackage) })]
internal static class ManagedCharacterPlayerSavePatch
{
    [HarmonyPriority(Priority.Last)]
    private static bool Prefix(Player __instance)
    {
        if (ServerManagerRuntime.CharacterLoadSaveSuppressed && ReferenceEquals(__instance, Player.m_localPlayer)) return false;
        CharacterPoisonPersistence.Capture(__instance);
        return true;
    }
}

[HarmonyPatch(typeof(PlayerProfile), nameof(PlayerProfile.Save))]
internal static class UnsafeCharacterProfileSavePatch
{
    private static bool Prefix(ref bool __result)
    {
        if (!ServerManagerRuntime.CharacterLoadSaveSuppressed) return true;
        __result = false;
        return false;
    }
}

[HarmonyPatch(typeof(PlayerProfile), nameof(PlayerProfile.SavePlayerData), new[] { typeof(Player) })]
internal static class UnsafeCharacterCapturePatch
{
    private static bool Prefix() => !ServerManagerRuntime.CharacterLoadSaveSuppressed;
}

[HarmonyPatch(
    typeof(Player),
    nameof(Player.Load),
    new[] { typeof(ZPackage) })]
internal static class ManagedCharacterPlayerLoadPatch
{
    private sealed class LoadState
    {
        internal bool Entered;
        internal bool Guarded;
        internal bool Failed;
    }

    [HarmonyPriority(Priority.First)]
    private static bool Prefix(Player __instance, out LoadState __state)
    {
        __state = new LoadState { Entered = ServerManagerRuntime.BeforePlayerLoad(__instance) };
        __state.Guarded = ServerManagerRuntime.ShouldValidatePlayerLoad(__instance);
        try
        {
            if (__state.Guarded && ServerManagerRuntime.CharacterLoadSaveBlocked)
            {
                __state.Failed = true;
                return false;
            }
            CharacterPoisonPersistence.BeforeLoad(__instance);
            return true;
        }
        catch (Exception error) when (__state.Guarded && !IntegrityCanonical.IsFatal(error))
        {
            __state.Failed = true;
            ServerManagerRuntime.RejectUnsafePlayerLoad(error);
            return false;
        }
    }

    [HarmonyPriority(Priority.Last)]
    private static Exception? Finalizer(
        Player __instance,
        LoadState? __state,
        bool __runOriginal,
        Exception? __exception)
    {
        try
        {
            if (__exception != null && IntegrityCanonical.IsFatal(__exception)) return __exception;
            // A higher-priority prefix can throw before our prefix creates
            // __state. Such a managed load still needs the no-save exit.
            if (__state == null && ServerManagerRuntime.ShouldValidatePlayerLoad(__instance))
                __state = new LoadState { Guarded = true };
            if (__state is { Guarded: true })
            {
                if (__state.Failed) return null;
                // Preserve the original game/mod throw site in the failure log.
                if (__exception != null) ExceptionDispatchInfo.Capture(__exception).Throw();
                if (!__runOriginal) throw new InvalidDataException("Another patch skipped the managed character load.");
            }
            // The game and installed mods own content restoration. Missing
            // prefabs and normal load-time changes do not invalidate a load.
            CharacterPoisonPersistence.AfterLoad(__instance, __runOriginal && __exception == null);
        }
        catch (Exception error) when (__state is { Guarded: true } && !IntegrityCanonical.IsFatal(error))
        {
            ServerManagerRuntime.RejectUnsafePlayerLoad(error);
            return null;
        }
        finally
        {
            ServerManagerRuntime.AfterPlayerLoad(__state?.Entered ?? false);
        }
        return __exception;
    }
}

// Recover only at the vanilla Load call site after the core profile has been
// read. A global EquipItem/EquipInventoryItems finalizer would also swallow
// failures from normal gameplay or from another mod's earlier load callbacks.
[HarmonyPatch(typeof(Player), nameof(Player.Load), new[] { typeof(ZPackage) })]
internal static class ManagedCharacterEquipmentRestorePatch
{
    private static readonly MethodInfo? EquipInventoryItems =
        AccessTools.DeclaredMethod(typeof(Player), "EquipInventoryItems", Type.EmptyTypes);

    [HarmonyPriority(Priority.Last)]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = new(instructions);
        MethodInfo? updatePieces = AccessTools.DeclaredMethod(typeof(Player), "UpdateAvailablePiecesList", Type.EmptyTypes);
        MethodInfo? updateEvents = AccessTools.DeclaredMethod(typeof(Player), nameof(Player.UpdateEvents), Type.EmptyTypes);
        FieldInfo? isLoading = AccessTools.DeclaredField(typeof(Player), "m_isLoading");
        MethodInfo? wrapper = AccessTools.DeclaredMethod(
            typeof(ManagedCharacterEquipmentRestorePatch), nameof(RestoreEquipment), new[] { typeof(Player) });

        List<int> meaningful = new();
        int equipCalls = 0;
        for (int index = 0; index < code.Count; ++index)
        {
            if (code[index].opcode != OpCodes.Nop) meaningful.Add(index);
            if (Calls(code[index], EquipInventoryItems)) ++equipCalls;
        }

        // The reviewed vanilla tail is: loading=false; refresh pieces;
        // equip saved items; update events; return. If it changes, retain the
        // original call and the existing strict Load failure guard.
        int start = meaningful.Count - 10;
        bool verified = EquipInventoryItems != null &&
            !EquipInventoryItems.IsStatic && EquipInventoryItems.ReturnType == typeof(void) &&
            isLoading is { IsStatic: false } && isLoading.FieldType == typeof(bool) &&
            updatePieces != null && updateEvents != null && wrapper != null &&
            equipCalls == 1 && start >= 0;
        if (verified)
        {
            CodeInstruction At(int offset) => code[meaningful[start + offset]];
            verified = At(0).opcode == OpCodes.Ldarg_0 && At(1).opcode == OpCodes.Ldc_I4_0 &&
                At(2).opcode == OpCodes.Stfld && Equals(At(2).operand, isLoading) &&
                At(3).opcode == OpCodes.Ldarg_0 && Calls(At(4), updatePieces) &&
                At(5).opcode == OpCodes.Ldarg_0 && Calls(At(6), EquipInventoryItems) &&
                At(7).opcode == OpCodes.Ldarg_0 && Calls(At(8), updateEvents) &&
                At(9).opcode == OpCodes.Ret;
        }
        if (!verified)
        {
            ServerManagerPlugin.Log.LogWarning(
                "The final Player.Load equipment call site was not recognized; " +
                "equipment recovery is disabled and strict character load protection remains active.");
            return code;
        }

        // Replace in place so Harmony labels and exception-block markers stay
        // attached. Invoke the real helper, including other mods' patches.
        CodeInstruction call = code[meaningful[start + 6]];
        call.opcode = OpCodes.Call;
        call.operand = wrapper;
        return code;
    }

    private static bool Calls(CodeInstruction instruction, MethodInfo? method) =>
        method != null && (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
        Equals(instruction.operand, method);

    private static void RestoreEquipment(Player player)
    {
        MethodInfo method = EquipInventoryItems ??
            throw new MissingMethodException(typeof(Player).FullName, "EquipInventoryItems");
        try
        {
            method.Invoke(player, null);
        }
        catch (TargetInvocationException invocation) when (invocation.InnerException != null)
        {
            Exception error = invocation.InnerException;
            while (error is TargetInvocationException nested && nested.InnerException != null)
                error = nested.InnerException;

            if (!IntegrityCanonical.IsFatal(error) &&
                ServerManagerRuntime.IsPlayerLoadInProgress &&
                ServerManagerRuntime.ShouldValidatePlayerLoad(player) &&
                !ServerManagerRuntime.CharacterLoadSaveBlocked)
            {
                // No retry, inventory rollback, or equipment clearing: those
                // actions can repeat mod side effects or discard valid data.
                try
                {
                    ServerManagerPlugin.Log.LogWarning(
                        "Character equipment restoration failed after the core data was read; " +
                        "continuing character loading without retrying equipment. Some items may remain " +
                        "unequipped or have incomplete effects; normal character saving remains enabled. " + error);
                }
                catch (Exception loggingError) when (!IntegrityCanonical.IsFatal(loggingError)) { }
                return;
            }

            // Do not hide fatal errors inside reflection's invocation wrapper,
            // and leave unmanaged/previously failed loads under their old policy.
            ExceptionDispatchInfo.Capture(error).Throw();
            throw;
        }
    }
}

[HarmonyPatch]
internal static class OperationalKickEntryPointPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(
            typeof(ZNet),
            nameof(ZNet.Kick),
            new[] { typeof(string) }) ??
            throw new MissingMethodException(typeof(ZNet).FullName, "Kick(string)");
        yield return AccessTools.Method(
            typeof(ZNet),
            "RPC_Kick",
            new[] { typeof(ZRpc), typeof(string) }) ??
            throw new MissingMethodException(typeof(ZNet).FullName, "RPC_Kick");
    }

    // Patch only the explicit console/admin kick call sites. Both overloads
    // of InternalKick are also used by ban/allowlist enforcement, so neither
    // may be intercepted globally. RPC_Kick's authorization and the client
    // branch of Kick remain untouched; a declined request runs vanilla code.
    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions,
        ILGenerator generator,
        MethodBase original)
    {
        List<CodeInstruction> code = new(instructions);
        MethodInfo? internalKick = AccessTools.Method(
            typeof(ZNet),
            "InternalKick",
            new[] { typeof(string) });
        MethodInfo? beginKick = AccessTools.Method(
            typeof(OperationalKickEntryPointPatch),
            nameof(TryBeginOperationalKickByUser));
        if (internalKick == null || beginKick == null)
        {
            throw new MissingMethodException(
                "The operational-kick call-site dependency is unavailable.");
        }

        OpCode loadUser = original.Name == nameof(ZNet.Kick)
            ? OpCodes.Ldarg_1
            : OpCodes.Ldarg_2;
        int callIndex = -1;
        int anchorCount = 0;
        for (int index = 0; index < code.Count; ++index)
        {
            if ((code[index].opcode == OpCodes.Call ||
                 code[index].opcode == OpCodes.Callvirt) &&
                Equals(code[index].operand, internalKick))
            {
                callIndex = index;
                ++anchorCount;
            }
        }

        int insertionIndex = callIndex - 2;
        if (anchorCount != 1 || insertionIndex < 0 ||
            callIndex + 1 >= code.Count ||
            code[insertionIndex].opcode != OpCodes.Ldarg_0 ||
            code[insertionIndex + 1].opcode != loadUser ||
            code[insertionIndex + 1].labels.Count != 0 ||
            code[insertionIndex + 1].blocks.Count != 0 ||
            code[callIndex].labels.Count != 0 ||
            code[callIndex].blocks.Count != 0)
        {
            throw new InvalidOperationException(
                "Could not locate the unique operational kick call site in " +
                original.Name + ". Refusing an unsafe kick patch.");
        }

        Label afterKick = generator.DefineLabel();
        code[callIndex + 1].labels.Add(afterKick);
        CodeInstruction loadServer = new(OpCodes.Ldarg_0);
        loadServer.labels.AddRange(code[insertionIndex].labels);
        loadServer.blocks.AddRange(code[insertionIndex].blocks);
        code[insertionIndex].labels.Clear();
        code[insertionIndex].blocks.Clear();
        code.InsertRange(insertionIndex, new[]
        {
            loadServer,
            new CodeInstruction(loadUser),
            new CodeInstruction(OpCodes.Call, beginKick),
            new CodeInstruction(OpCodes.Brtrue, afterKick)
        });
        return code;
    }

    private static bool TryBeginOperationalKickByUser(ZNet server, string user)
    {
        if (!server.IsServer() ||
            ZNet.m_onlineBackend != OnlineBackendType.Steamworks ||
            string.IsNullOrEmpty(user))
        {
            return false;
        }

        try
        {
            // Preserve vanilla's host-ID-first, exact-name-second targeting.
            // Never resolve names ahead of a matching authenticated host ID.
            string? host = GetVanillaSteamHostCandidate(user);
            ZNetPeer? peer = host == null ? null : server.GetPeerByHostName(host);
            peer ??= server.GetPeerByPlayerName(user);
            return peer != null &&
                   ServerManagerRuntime.TryBeginOperationalKick(server, peer);
        }
        catch (Exception exception) when (!IntegrityCanonical.IsFatal(exception))
        {
            // Failure to begin an optional final save must not cancel an
            // authorized kick. The original InternalKick call follows false.
            try
            {
                ServerManagerPlugin.Log.LogWarning(
                    "Could not begin the operational-kick final save; " +
                    "the original kick will continue: " + exception.Message);
            }
            catch (Exception loggingException) when (
                !IntegrityCanonical.IsFatal(loggingException))
            {
                // Logging is also non-blocking for the original kick.
            }

            return false;
        }
    }

    internal static string? GetVanillaSteamHostCandidate(string user)
    {
        // Installed Splatform.PlatformUserID.TryParse splits on the first '_'
        // only when both sides are nonempty. Platform equality is ordinal and
        // case-sensitive. Mirror that small rule without a new assembly ref.
        int separator = user.IndexOf('_');
        if (separator <= 0 || separator == user.Length - 1)
        {
            return user;
        }

        return string.Equals(
            user.Substring(0, separator),
            "Steam",
            StringComparison.Ordinal)
            ? user.Substring(separator + 1)
            : null;
    }
}

[HarmonyPatch(
    typeof(ZNet),
    nameof(ZNet.Disconnect),
    new[] { typeof(ZNetPeer) })]
internal static class DisconnectCleanupPatch
{
    private static void Prefix(ZNet __instance, ZNetPeer peer)
    {
        ServerManagerRuntime.BeforeDisconnect(__instance, peer);
    }
}

[HarmonyPatch(typeof(ZNet), "StopAll")]
internal static class NetworkShutdownCleanupPatch
{
    private static void Prefix(ZNet __instance, out bool __state)
    {
        __state = false;
        try
        {
            __state = ServerManagerRuntime.BeforeNetworkShutdown(__instance);
        }
        catch (Exception exception) when (
            !IntegrityCanonical.IsFatal(exception))
        {
            ServerManagerRuntime.ReportNetworkShutdownHookFailure(
                "StopAll prefix",
                exception);
        }
    }

    private static Exception? Finalizer(
        ZNet __instance,
        bool __state,
        Exception? __exception)
    {
        try
        {
            ServerManagerRuntime.AfterNetworkShutdown(
                __instance,
                __state,
                __exception);
        }
        catch (Exception exception) when (
            !IntegrityCanonical.IsFatal(exception))
        {
            ServerManagerRuntime.ReportNetworkShutdownHookFailure(
                "StopAll finalizer",
                exception);
        }

        return __exception;
    }
}

[HarmonyPatch(typeof(FejdStartup), "ShowConnectError")]
internal static class ConnectionErrorPatch
{
    [HarmonyPriority(Priority.First)]
    private static void Prefix(FejdStartup __instance)
    {
        ClientMenuBranding.OnConnectionError();
        ConnectionErrorPanelPresentation.BeforeShow(__instance);
    }

    [HarmonyPriority(Priority.Last)]
    private static void Postfix(FejdStartup __instance)
    {
        ConnectionErrorPanelPresentation.AfterShow(__instance);
    }
}

[HarmonyPatch(typeof(FejdStartup), "Update")]
internal static class ConnectionErrorPanelUpdatePatch
{
    [HarmonyPriority(Priority.Last)]
    private static void Postfix(FejdStartup __instance) => ConnectionErrorPanelPresentation.Tick(__instance);
}

[HarmonyPatch(typeof(FejdStartup), "OnConnectionFailedOk")]
internal static class ConnectionErrorPanelAcknowledgePatch
{
    private static void Postfix(FejdStartup __instance)
    {
        ConnectionErrorPanelPresentation.AfterAcknowledged(__instance);
    }
}

[HarmonyPatch(typeof(FejdStartup), "OnDestroy")]
internal static class ClientUiStartupDestroyPatch
{
    private static void Prefix(FejdStartup __instance)
    {
        ClientMenuBranding.BeforeStartupDestroyed(__instance);
        ConnectionErrorPanelPresentation.BeforeStartupDestroyed(__instance);
    }
}
