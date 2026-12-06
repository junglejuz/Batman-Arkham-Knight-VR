#pragma once
#include <windows.h>
namespace akvr::mouse {
inline bool isolate_gameplay(bool session,bool screen,bool pause,bool menuScene,bool mainMenu) {
    return session && !screen && !pause && !menuScene && !mainMenu;
}
inline bool window_input(UINT message,bool rawMouse) {
    return (message>=WM_MOUSEFIRST && message<=WM_MOUSELAST) || (message==WM_INPUT && rawMouse);
}
}
