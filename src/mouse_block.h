#pragma once
// Isolate the game's physical/desktop mouse while VR gameplay or its panel owns input.
void akvr_mouse_block_install(bool (*blocked)()); // once, after the game's window exists
unsigned akvr_mouse_block_reads();                // mouse reads / event batches blanked so far
bool akvr_mouse_block_window_message(unsigned message, long long parameter);
