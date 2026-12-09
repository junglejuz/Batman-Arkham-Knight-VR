// AKVR — gamepad capture + ImGui navigation feed (interactive settings menu)
// ------------------------------------------------------------------
// We want the physical controller to drive the settings panel WITHOUT the game
// also reacting (Batman jumping/moving while you nudge a slider). To do that we
// intercept the game's controller reads (XInputGetState) and, while "menu mode"
// is on, hand the game a neutral/empty controller — while we separately read the
// REAL controller (through the un-intercepted original) and feed it to the menu.
// ------------------------------------------------------------------
#pragma once

// Install the XInputGetState interception. Lazy + idempotent — call each frame
// until it succeeds (the game may load its input DLL after us).
void akvr_gamepad_install();
unsigned long long akvr_gamepad_right_stick_ms();   // SWINGEASE: ms since the right stick was last off centre
bool akvr_gamepad_recent_turn();
bool akvr_gamepad_turn_active();
unsigned long long akvr_gamepad_grapple_press_tick();
unsigned long long akvr_gamepad_left_trigger_ms();  // AIMTRIGGER: ms since the left trigger was last held
const char*        akvr_gamepad_trigger_diag();     // AIMTRIGGER2: status line

// Menu mode: when ON, the game sees an empty controller (so it ignores the pad
// while you're in the settings menu); the menu gets the real controller instead.
void akvr_gamepad_set_menu(bool on);
bool akvr_gamepad_menu();

// Sample OpenXR or XInput once on the Present thread before processing panel input.
void akvr_gamepad_poll_menu();
bool akvr_gamepad_consume_menu_close();
int akvr_gamepad_menu_tweak_direction();

// Edge-detected hold of both stick clicks, including while menu mode masks gameplay input.
bool akvr_gamepad_menu_chord_pressed();
bool akvr_gamepad_chord_double_tap();   // FIRSTPERSON: two quick clicks of both sticks (once per double tap)

// Diagnostics: what we are actually doing to the game's view of the pad. If the game
// stops responding to the controller, this says whether WE are starving it (blanking)
// or whether the pad isn't reaching us either (connected=false / buttons stuck at 0).
struct GamepadDiag
{
    bool           hooked;      // our XInput detour is installed
    bool           connected;   // the real pad reads OK
    bool           blanking;    // we are zeroing the pad for the game right now
    unsigned short buttons;     // raw button bits from the REAL pad
    short          lx, ly;      // raw left stick
};
GamepadDiag akvr_gamepad_diag();

// Feed panel navigation before ImGui::NewFrame(), or release its keys when closing.
void akvr_gamepad_feed_imgui(bool muteLeftRight, bool closing);
