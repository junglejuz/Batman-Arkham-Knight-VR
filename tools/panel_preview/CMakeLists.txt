# KNIGHTPANEL preview (2026-12-09): the in-headset panel drawn without the game, one picture per section. Not shipped.
# build: cmake -S . -B build -A x64 && cmake --build build --config Release ; run: build/Release/knight_panel_preview.exe <out> <mine|fork> [focusRow]
cmake_minimum_required(VERSION 3.20)
project(knight_panel_preview CXX)
set(CMAKE_CXX_STANDARD 17)
if(NOT IMGUI)
  set(IMGUI "${CMAKE_CURRENT_SOURCE_DIR}/../../../references/imgui")   # -DIMGUI=<dir> to test another imgui (the fork pins its own)
endif()
add_executable(knight_panel_preview preview.cpp ../../src/panel/knight_panel_ui.cpp
  ${IMGUI}/imgui.cpp ${IMGUI}/imgui_draw.cpp ${IMGUI}/imgui_tables.cpp ${IMGUI}/imgui_widgets.cpp ${IMGUI}/backends/imgui_impl_dx11.cpp)
target_include_directories(knight_panel_preview PRIVATE ../../src ../../src/panel ${IMGUI} ${IMGUI}/backends)
target_compile_options(knight_panel_preview PRIVATE /utf-8 /MP)
target_link_libraries(knight_panel_preview PRIVATE d3d11 dxgi d3dcompiler)
