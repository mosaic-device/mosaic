#pragma once
#include "esp_err.h"
#include "lvgl.h"
#include <cstdint>
namespace mosaic::drivers::rotation {
// Gives the display a second draw buffer, so LVGL draws one strip of the screen while the PPA
// rotates the previous one into the frame buffer. Hold the display lock. On failure the
// display keeps its single buffer and works as before, only slower.
esp_err_t start(lv_display_t* display);
// For diagnostics: a finished count that stays behind means the PPA has stalled. Any task.
struct Counts {
    uint32_t started;
    uint32_t finished;
};
Counts counts();
}
