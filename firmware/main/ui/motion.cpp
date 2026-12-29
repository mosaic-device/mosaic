#include "motion.hpp"
namespace mosaic::ui::motion {
namespace {
    constexpr int32_t kDistance = 48;

    void move_x(void* object, int32_t value) {
        lv_obj_set_style_translate_x(static_cast<lv_obj_t*>(object), value, 0);
    }
    void move_y(void* object, int32_t value) {
        lv_obj_set_style_translate_y(static_cast<lv_obj_t*>(object), value, 0);
    }
}
void enter(lv_obj_t* object, From from) {
    const bool sideways = from == From::right || from == From::left;
    const int32_t start = from == From::right || from == From::below ? kDistance : -kDistance;
    // An earlier move along the other axis would leave this one arriving at an angle.
    lv_anim_delete(object, sideways ? move_y : move_x);
    (sideways ? move_y : move_x)(object, 0);
    lv_anim_t animation;
    lv_anim_init(&animation);
    lv_anim_set_var(&animation, object);
    lv_anim_set_exec_cb(&animation, sideways ? move_x : move_y);
    lv_anim_set_values(&animation, start, 0);
    lv_anim_set_duration(&animation, kEnterMs);
    lv_anim_set_path_cb(&animation, lv_anim_path_ease_out);
    lv_anim_start(&animation);
}
}
