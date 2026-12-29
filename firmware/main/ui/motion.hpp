#pragma once
#include <cstdint>
#include "lvgl.h"
namespace mosaic::ui::motion {
// A screen or view arriving, and a control moving to its new value.
inline constexpr uint32_t kEnterMs = 220;
inline constexpr uint32_t kControlMs = 150;

// Where something arrives from.
enum class From : uint8_t { right, left, below, above };

// Settles object into its place from a short distance away. It is laid out, focusable and
// pressable from the start, and calling again restarts it. It moves without fading: fading a
// whole screen is the slowest thing the display does. LVGL context.
void enter(lv_obj_t* object, From from);
}
