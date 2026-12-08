using System;
using System.IO;
using System.Security.Cryptography;
using BmSDK.BmGame;
using BmSDK.Framework;
using Debug = BmSDK.Framework.Debug;

namespace AKVRNativeSettings;

[Script]
public sealed class PauseMenuObserver : Script
{
    private const string SupportedExecutable = "2684B84DEC2C31E5A00BFF070B00AE41D4FED4FC4BADE51E0D5BC64BFE1B83DB";
    private const int MaxTransitions = 24;
    private bool _configured;
    private bool _armed;
    private long _nextSample;
    private nint _lastMovie;
    private int _transitions;
    private RPlayerController? _controller;
    private ObservePausedController? _pausedTick;
    private PackagedPauseMenu? _packagedMenu;

    public override void Main() => Configure();

    public override void OnLoad() => Configure();

    private void Configure()
    {
        if (_configured) return;
        _configured = true;
        string? executable = Environment.ProcessPath;
        string? directory = Path.GetDirectoryName(executable);
        if (executable == null || directory == null) return;
        bool overrideEnabled = File.Exists(Path.Combine(directory, "akvr_br_options_package.enable"));
        if (!overrideEnabled && !File.Exists(Path.Combine(directory, "akvr_native_settings_observe.enable"))) return;

        try
        {
            using var stream = File.OpenRead(executable);
            if (Convert.ToHexString(SHA256.HashData(stream)) != SupportedExecutable)
            {
                Debug.Log("AKVR pause observer: unsupported executable");
                return;
            }
            if (overrideEnabled)
            {
                _packagedMenu = PackagedPauseMenu.Load(directory);
                if (_packagedMenu != null) TakedownHighlight.Load(directory);
            }
        }
        catch (IOException)
        {
            Debug.Log("AKVR pause observer: unable to read executable");
            return;
        }
        _armed = true;
        Debug.Log("AKVR pause observer: armed");
    }

    public override void OnEnterMenu() => Detach();

    public override void OnEnterGame() => Detach();

    public override void OnUnload()
    {
        TakedownHighlight.Unload();
        Detach();
    }

    private void Detach()
    {
        TakedownHighlight.Restore();
        if (_controller is { IsValid: true } && _pausedTick != null)
            _controller.DetachScriptComponent(_pausedTick);
        _controller = null;
        _pausedTick = null;
        _lastMovie = 0;
    }

    public override void OnTick()
    {
        if (!_configured) Configure();
        if (!_armed) return;
        var controller = Game.GetPlayerController(0);
        if (controller is not { IsValid: true, Pawn: RPawnPlayer { IsValid: true, bDeleteMe: false } }) return;
        if (_controller?.Ptr != controller.Ptr)
        {
            Detach();
            _controller = controller;
            _pausedTick = new ObservePausedController(Observe);
            controller.AttachScriptComponent(_pausedTick);
        }
        if (_packagedMenu != null && controller.Pawn is RPawnPlayer player)
            TakedownHighlight.Update(player);
        Observe(controller);
    }

    private void Observe(RPlayerController controller)
    {
        if (!_armed || !controller.IsValid) return;
        long now = Environment.TickCount64;
        if (now < _nextSample) return;
        _nextSample = now + 125;
        try
        {
            var movie = controller.PauseMenuMovie;
            nint current = movie is { IsValid: true, bMovieIsOpen: true } ? movie.Ptr : 0;
            if (current != _lastMovie)
            {
                _lastMovie = current;
                _packagedMenu?.OnPauseMovieChanged(current == 0 ? null : movie);
                if (_transitions++ < MaxTransitions)
                {
                    if (current == 0)
                        Debug.Log("AKVR pause observer: pause screen closed");
                    else
                        Debug.Log($"AKVR pause observer: {movie!.GetType().Name} asset={movie.MovieInfo?.GetPathName()} menu={movie.MenuPath}");
                }
            }
            if (current != 0 && movie is RGFxMovieUI_Pause pause)
                _packagedMenu?.ObserveSelection(pause);
        }
        catch (Exception error)
        {
            _armed = false;
            Debug.Log($"AKVR pause observer: stopped after {error.GetType().Name}");
        }
    }
}

// The wrist hologram already uses this gameplay function in the combined build.
// Attach only to the live player controller and leave the GFx functions untouched.
[ScriptComponent]
public sealed class ObservePausedController(Action<RPlayerController> observe) : ScriptComponent<RPlayerController>
{
    [ComponentRedirect(nameof(RPlayerController.PausedTick))]
    private void PausedTick(float deltaTime)
    {
        Owner.PausedTick(deltaTime);
        observe(Owner);
    }
}
