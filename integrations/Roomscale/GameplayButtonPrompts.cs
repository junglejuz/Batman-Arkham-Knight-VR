using System;
using System.Runtime.InteropServices;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Framework;
using BmSDK.GFxUI;
using Icon = BmSDK.BmGame.RHUDPrompt.EControlIcon;

namespace AKVRRoomscale;

[Script]
public sealed class GameplayButtonPrompts : Script
{
    private enum Action : int { None, Grapnel, CallBatmobile, Crouch, DetectiveMode }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PromptButton(Action action);

    private static readonly string[] ProxyNames = { "dinput8Hooked.dll", "dinput8.dll", "version.dll" };
    private static PromptButton? _promptButton;
    private static long _nextResolve;
    private static int _seen;
    private static int _changed;
    private static int _unrecognized;
    private static RHudModuleTargets? _grapnelHud;
    private static int _appliedGrapnelButton;
    private static long _nextGrapnelUpdate;

    public override void OnEnterMenu() => ClearGrapnelHud();
    public override void OnEnterGame() => ClearGrapnelHud();

    private static void ClearGrapnelHud()
    {
        _grapnelHud = null;
        _appliedGrapnelButton = 0;
        _nextGrapnelUpdate = 0;
    }

    private static int GetButton(Action action)
    {
        if (_promptButton == null && Environment.TickCount64 >= _nextResolve)
        {
            _nextResolve = Environment.TickCount64 + 1000;
            foreach (string name in ProxyNames)
            {
                var module = GetModuleHandleW(name);
                if (module == IntPtr.Zero || !NativeLibrary.TryGetExport(module, "akvr_gameplay_prompt_button", out var export))
                    continue;
                _promptButton = Marshal.GetDelegateForFunctionPointer<PromptButton>(export);
                Debug.Log("AKVR button prompts: binding bridge ready");
                break;
            }
        }
        return _promptButton?.Invoke(action) ?? 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string name);

    [Redirect(typeof(RHudModuleStoryMode), nameof(RHudModuleStoryMode.SetPromptPrivate))]
    private static void SetStoryPrompt(RHudModuleStoryMode hud, int id, bool main,
        FString padText, FString pcText, FString label, float alpha)
    {
        Action action = id switch
        {
            (int)Icon.CI_UseGrapple => Action.Grapnel,
            (int)Icon.CI_CallBatmobile => Action.CallBatmobile,
            (int)Icon.CI_Crouch => Action.Crouch,
            (int)Icon.CI_ToggleDetectiveMode => Action.DetectiveMode,
            _ => Action.None
        };
        string? updated = action == Action.None ? null : Rewrite(hud, action, padText, (Icon)id, 1 << (int)action);
        if (updated == null)
        {
            hud.SetPromptPrivate(id, main, padText, pcText, label, alpha);
            return;
        }
        using var replacement = new FString(updated);
        hud.SetPromptPrivate(id, main, replacement, pcText, label, alpha);
    }

    [Redirect(typeof(RHudModuleTargets), nameof(RHudModuleTargets.SetGrappleTarget2D))]
    private static void SetGrapnelTarget(RHudModuleTargets hud, FString text, float x, float y, float depth)
    {
        // The target string is an animation label (such as GrappleLedges).
        // Its frame script sets the controller/keyboard text on a child widget.
        hud.SetGrappleTarget2D(text, x, y, depth);
        WorldIndicatorCapture.Record("grapple_hud", hud.Ptr, 0, new System.Numerics.Vector3(x, y, depth));
        if (!ReferenceEquals(_grapnelHud, hud))
        {
            ClearGrapnelHud();
            _grapnelHud = hud;
        }
    }

    public override void OnTick()
    {
        long now = Environment.TickCount64;
        if (now < _nextGrapnelUpdate || _grapnelHud is not { IsValid: true, ScreenGrappleVisible: true } hud)
            return;
        int button = GetButton(Action.Grapnel);
        if (button == 0 && _appliedGrapnelButton == 0)
            return;
        _nextGrapnelUpdate = now + 100;

        try
        {
            if (hud.GfxParentMovie is not { IsValid: true } movie)
                movie = hud.ModularHudMovie;
            const string arrayMember = ".ConsolidatedArray";
            string? arrayPath = hud.CachedVariable_ConsolidatedArray.ToString();
            if (movie is not { IsValid: true } || arrayPath == null || !arrayPath.EndsWith(arrayMember, StringComparison.Ordinal))
            {
                LogOnce(ref _unrecognized, 1, $"Grapnel targets movie not ready (array path: {arrayPath})");
                return;
            }

            // Match the stock HUD's SetText call and only substitute its pad argument.
            using var path = new FString(arrayPath[..^arrayMember.Length] + ".GrandMaster.AnytimeGrappleIcon.grappleprompt");
            if (movie.GetVariableObject(path) is not { IsValid: true } prompt)
            {
                LogOnce(ref _unrecognized, 1, $"Grapnel widget unavailable at {path}");
                return;
            }
            using var method = new FString("SetText");
            using var pad = new FString(button switch
            {
                0x1000 => "$Hud.AkvrGrapnelPadA",
                0x2000 => "$Hud.AkvrGrapnelPadB",
                0x4000 => "$Hud.AkvrGrapnelPadX",
                0x8000 => "$Hud.AkvrGrapnelPadY",
                _ => "$Hud.GrapplePromptPad"
            });
            using var keyboard = new FString("$Hud.GrapplePromptKey");
            using var args = new TArray<GFxMoviePlayer.FASValue>(2)
            {
                new() { Type = GFxMoviePlayer.ASType.AS_String, S = pad },
                new() { Type = GFxMoviePlayer.ASType.AS_String, S = keyboard }
            };
            prompt.Invoke(method, args);
            _appliedGrapnelButton = button;
            if (button != 0)
                LogOnce(ref _changed, 1, $"updated the Grapnel widget to {pad}");
        }
        catch (Exception e)
        {
            LogOnce(ref _unrecognized, 1, $"Grapnel widget update failed: {e.Message}");
        }
    }

    private static string? Rewrite(RHudModule hud, Action action, FString text, Icon originalIcon, int logBit)
    {
        try
        {
            if ((_seen & logBit) == 0)
                LogOnce(ref _seen, logBit, $"HUD call reached ({action}, {hud.GetType().Name})");
            int binding = GetButton(action);
            if (action == Action.DetectiveMode)
                return binding == 0x0001 ? "Tap grip by headset" : null;
            var (buttonTag, buttonIcon) = binding switch
            {
                0x0080 => ("{PAD_RIGHTSTICK_CLICK}", Icon.CI_UI_R3),
                0x1000 => ("{PAD_A}", Icon.CI_UI_A),
                0x2000 => ("{PAD_B}", Icon.CI_UI_B),
                0x4000 => ("{PAD_X}", Icon.CI_UI_X),
                0x8000 => ("{PAD_Y}", Icon.CI_UI_Y),
                _ => (null, Icon.CI_UI_A)
            };
            if (buttonTag == null || text.ToString() is not { Length: > 0 } value)
                return null;

            if (action == Action.Crouch && hud.ModularHudMovie is { IsValid: true } crouchMovie)
            {
                using var formatted = crouchMovie.XI_GetPromptStr((int)buttonIcon, true);
                return string.IsNullOrEmpty(formatted.ToString()) ? buttonTag : formatted.ToString();
            }
            var (stockTag, actionTag) = action switch
            {
                Action.Grapnel => ("{PAD_RB}", "{?UseGrapple}"),
                Action.Crouch => ("{PAD_RT}", "{?Crouch}"),
                _ => ("{PAD_LB}", "{?CallBatmobile}")
            };
            string? result = null;
            if (action == Action.Crouch)
                result = buttonTag;
            else if (value.Contains(stockTag, StringComparison.Ordinal))
                result = value.Replace(stockTag, buttonTag, StringComparison.Ordinal);
            else if (value.Contains(actionTag, StringComparison.Ordinal))
                result = value.Replace(actionTag, buttonTag, StringComparison.Ordinal);
            else if (hud.ModularHudMovie is { IsValid: true } movie)
                result = ReplaceFormattedGlyph(movie, value, originalIcon, buttonIcon);

            if (result != null && result != value)
            {
                if ((_changed & logBit) == 0)
                    LogOnce(ref _changed, logBit, $"changed {action} to {buttonIcon} ({hud.GetType().Name})");
                return result;
            }
            if (result == null && (_unrecognized & logBit) == 0)
                LogOnce(ref _unrecognized, logBit, $"unrecognized {action} HUD text ({hud.GetType().Name}): {value[..Math.Min(value.Length, 120)]}");
        }
        catch (Exception e)
        {
            LogOnce(ref _unrecognized, logBit, $"{action} lookup failed: {e.Message}");
        }
        return null;
    }

    private static string? ReplaceFormattedGlyph(RGFxMovie movie, string value, Icon original, Icon replacement)
    {
        // Keep the original formatter for expanded glyphs and match the full value.
        // The target call also receives keyboard strings and empty strings.
        using var stock = movie.XI_GetPromptStr((int)original, true);
        if (value == stock.ToString())
        {
            using var button = movie.XI_GetPromptStr((int)replacement, true);
            return button.ToString();
        }
        using var stockAlt = movie.XI_GetPromptStr2((int)original, true);
        if (value != stockAlt.ToString())
            return null;
        using var buttonAlt = movie.XI_GetPromptStr2((int)replacement, true);
        return buttonAlt.ToString();
    }

    private static void LogOnce(ref int mask, int bit, string message)
    {
        if ((mask & bit) != 0)
            return;
        mask |= bit;
        Debug.Log("AKVR button prompts: " + message);
    }
}
