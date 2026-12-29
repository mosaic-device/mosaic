#include "display_benchmark.hpp"

#include "../drivers/display.hpp"
#include "components/controls.hpp"
#include "generated/design_tokens.h"

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdio>
#include <cstdlib>

#include "esp_heap_caps.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "esp_private/freertos_debug.h"

namespace {
// Time the frame being drawn has spent in each stage outside LVGL's own drawing.
// Written on the LVGL task; other tasks' cache syncs are left out.
int64_t s_wait_us = 0; // For the panel to release a frame buffer.
int64_t s_sync_us = 0; // Syncing the cache.
int64_t s_copy_us = 0; // Copying unchanged areas between frame buffers.
TaskHandle_t s_lvgl_task = nullptr;

class Timed {
public:
    explicit Timed(int64_t& total)
        : total_(total)
        , start_(esp_timer_get_time()) { }
    ~Timed() {
        if (xTaskGetCurrentTaskHandle() == s_lvgl_task)
            total_ += esp_timer_get_time() - start_;
    }
    Timed(const Timed&) = delete;
    Timed& operator=(const Timed&) = delete;

private:
    int64_t& total_;
    int64_t start_;
};
}

// Private adapter functions keep opaque pointers here, rather than its internal headers.
extern "C" void* __real_display_bridge_pipeline_wait_free_buf(void* pipeline);
extern "C" void* __wrap_display_bridge_pipeline_wait_free_buf(void* pipeline) {
    const Timed timed(s_wait_us);
    return __real_display_bridge_pipeline_wait_free_buf(pipeline);
}
extern "C" esp_err_t __real_display_bridge_dma2d_copy_sync(const void* transfer, TickType_t timeout);
extern "C" esp_err_t __wrap_display_bridge_dma2d_copy_sync(const void* transfer, TickType_t timeout) {
    const Timed timed(s_copy_us);
    return __real_display_bridge_dma2d_copy_sync(transfer, timeout);
}
extern "C" esp_err_t __real_esp_cache_msync(void* address, size_t size, int flags);
extern "C" esp_err_t __wrap_esp_cache_msync(void* address, size_t size, int flags) {
    if (xPortInIsrContext())
        return __real_esp_cache_msync(address, size, flags);
    const Timed timed(s_sync_us);
    return __real_esp_cache_msync(address, size, flags);
}

namespace mosaic::ui::benchmark {
namespace {
    namespace display = drivers::display;

    constexpr size_t kMaxFrames = 1024;
    constexpr int32_t kWidth = 1280;
    constexpr uint32_t kRows = 8;

    struct Scene {
        lv_obj_t* screen;
        lv_obj_t* page;
        lv_obj_t* other;
        lv_obj_t* list;
        lv_obj_t* card;
    };
    struct Scenario {
        const char* name;
        void (*step)(const Scene& scene, uint32_t frame);
    };

    // Everything below is touched on the LVGL task, or by the console while it holds the lock.
    Scene s_scene { };
    const Scenario* s_scenario = nullptr;
    std::array<uint32_t, kMaxFrames> s_work_us;
    size_t s_frames = 0;
    uint32_t s_step = 0;
    uint32_t s_flushes = 0;
    // Totals over the measured frames.
    int64_t s_sync_total = 0;
    int64_t s_copy_total = 0;
    int64_t s_refresh_started = 0;
    int64_t s_first = 0;
    int64_t s_last = 0;
    bool s_rendered = false;
    bool s_step_due = false;

    // Down and back up between 0 and limit.
    int32_t sweep(uint32_t frame, int32_t step, int32_t limit) {
        const int32_t at = static_cast<int32_t>(frame) * step % (2 * limit);
        return at <= limit ? at : 2 * limit - at;
    }

    constexpr Scenario kScenarios[] = {
        // Redraws every pixel: the cost of any full-screen change.
        { "full", [](const Scene& s, uint32_t) { lv_obj_invalidate(s.screen); } },
        // Swaps two screens, as navigation does now.
        { "swap",
            [](const Scene& s, uint32_t frame) {
                lv_obj_set_flag(s.page, LV_OBJ_FLAG_HIDDEN, frame % 2 == 0);
                lv_obj_set_flag(s.other, LV_OBJ_FLAG_HIDDEN, frame % 2 != 0);
            } },
        { "slide",
            [](const Scene& s, uint32_t frame) { lv_obj_set_style_translate_x(s.page, sweep(frame, 64, kWidth), 0); } },
        // A screen settling in, as motion::enter() moves it.
        { "enter",
            [](const Scene& s, uint32_t frame) { lv_obj_set_style_translate_x(s.page, sweep(frame, 6, 48), 0); } },
        { "fade",
            [](const Scene& s, uint32_t frame) {
                lv_obj_set_style_opa(s.page, static_cast<lv_opa_t>(sweep(frame, 15, 240)), 0);
            } },
        // Starts one step in: a motion that changes nothing draws no frame, and so never continues.
        { "scroll",
            [](const Scene& s, uint32_t frame) {
                lv_obj_scroll_to_y(s.list, sweep(frame + 1, 12, 300), LV_ANIM_OFF);
            } },
        { "focus",
            [](const Scene& s, uint32_t frame) {
                lv_obj_remove_state(lv_obj_get_child(s.list, static_cast<int32_t>(frame % 4)), LV_STATE_FOCUSED);
                lv_obj_add_state(lv_obj_get_child(s.list, static_cast<int32_t>((frame + 1) % 4)), LV_STATE_FOCUSED);
            } },
        // One notification-sized card moving a little, over an empty screen.
        { "card",
            [](const Scene& s, uint32_t frame) { lv_obj_set_style_translate_y(s.card, sweep(frame, 4, 48), 0); } },
    };

    void on_display(lv_event_t* e) {
        switch (lv_event_get_code(e)) {
        case LV_EVENT_REFR_START:
            s_refresh_started = esp_timer_get_time();
            s_lvgl_task = xTaskGetCurrentTaskHandle();
            s_wait_us = s_sync_us = s_copy_us = 0;
            s_rendered = false;
            break;
        case LV_EVENT_FLUSH_START:
            s_rendered = true;
            ++s_flushes;
            break;
        case LV_EVENT_REFR_READY: {
            if (!s_scenario || !s_rendered)
                break;
            const int64_t now = esp_timer_get_time();
            if (s_step > 2 && s_frames < kMaxFrames) { // The first frames also draw the scene itself.
                if (s_frames == 0)
                    s_first = s_refresh_started;
                s_last = now;
                s_work_us[s_frames++] = static_cast<uint32_t>(now - s_refresh_started - s_wait_us);
                s_sync_total += s_sync_us;
                s_copy_total += s_copy_us;
            } else if (s_frames == 0) {
                s_flushes = 0;
            }
            s_step_due = true;
            break;
        }
        default:
            break;
        }
    }
    void on_step(lv_timer_t*) {
        if (!s_scenario || !s_step_due)
            return;
        s_step_due = false;
        s_scenario->step(s_scene, s_step++);
    }

    lv_obj_t* make_page(lv_obj_t* screen, const char* title, lv_obj_t** list_out) {
        auto* container = lv_obj_create(screen);
        lv_obj_remove_style_all(container);
        lv_obj_add_flag(container, LV_OBJ_FLAG_IGNORE_LAYOUT);
        auto* page = components::page(container);
        components::header(page, title);
        auto* list = components::fill(page);
        lv_obj_set_style_pad_row(list, TOKEN_SPACE_3, 0);
        lv_obj_set_style_pad_all(list, TOKEN_FOCUS_OFFSET + TOKEN_FOCUS_WIDTH, 0);
        lv_obj_add_flag(list, LV_OBJ_FLAG_SCROLLABLE);
        lv_obj_set_scrollbar_mode(list, LV_SCROLLBAR_MODE_OFF);
        for (uint32_t i = 0; i < kRows; ++i)
            components::render_switch(components::switch_row(list, "Quiet while a meeting is on", { }), i % 2 == 0);
        *list_out = list;
        return page;
    }
    void build() {
        auto* screen = lv_obj_create(nullptr);
        lv_obj_set_style_bg_color(screen, lv_color_hex(TOKEN_COLOR_BACKGROUND_DARK), 0);
        lv_obj_set_style_bg_opa(screen, LV_OPA_COVER, 0);
        lv_obj_set_style_pad_all(screen, TOKEN_SPACE_8, 0);
        lv_obj_remove_flag(screen, LV_OBJ_FLAG_SCROLLABLE);
        s_scene = { };
        s_scene.screen = screen;
        lv_obj_t* unused = nullptr;
        s_scene.other = make_page(screen, "Notifications", &unused);
        s_scene.page = make_page(screen, "Settings", &s_scene.list);
        s_scene.card = components::card(screen);
        lv_obj_set_width(s_scene.card, lv_pct(70));
        lv_obj_center(s_scene.card);
        components::text(s_scene.card, "GitHub", styles::Text::caption, true);
        components::text(s_scene.card, "Review requested on the pairing screen", styles::Text::heading);
        components::text(s_scene.card, "One of your teammates asked you to look at a change before it merges.");
    }

    void measure(const Scenario& scenario, uint32_t duration_ms) {
        if (!display::lock()) {
            std::printf("BENCH,%s,display busy\n", scenario.name);
            return;
        }
        const bool card = scenario.name[0] == 'c';
        lv_obj_set_flag(s_scene.page, LV_OBJ_FLAG_HIDDEN, card);
        lv_obj_add_flag(s_scene.other, LV_OBJ_FLAG_HIDDEN);
        lv_obj_set_flag(s_scene.card, LV_OBJ_FLAG_HIDDEN, !card);
        lv_obj_set_style_translate_x(s_scene.page, 0, 0);
        lv_obj_set_style_opa(s_scene.page, LV_OPA_COVER, 0);
        lv_obj_scroll_to_y(s_scene.list, 0, LV_ANIM_OFF);
        lv_obj_invalidate(s_scene.screen);
        s_frames = 0;
        s_step = 0;
        s_flushes = 0;
        s_sync_total = s_copy_total = 0;
        s_step_due = false;
        s_scenario = &scenario;
        display::unlock();

        vTaskDelay(pdMS_TO_TICKS(duration_ms));

        while (!display::lock()) { }
        s_scenario = nullptr;
        const size_t frames = s_frames;
        const uint32_t flushes = s_flushes;
        const int64_t elapsed = s_last - s_first;
        const std::array totals { s_sync_total, s_copy_total };
        display::unlock();
        if (frames < 2) {
            std::printf("BENCH,%s,no frames\n", scenario.name);
            return;
        }
        // Tenths, so the output needs no floating-point printf.
        const auto end = s_work_us.begin() + static_cast<std::ptrdiff_t>(frames);
        uint64_t total = 0;
        for (auto at = s_work_us.begin(); at != end; ++at)
            total += *at;
        std::sort(s_work_us.begin(), end);
        const auto fps = static_cast<unsigned>(static_cast<int64_t>(frames) * 10'000'000 / elapsed);
        const auto average = static_cast<unsigned>(total / frames / 100);
        const auto p95 = static_cast<unsigned>(s_work_us[frames * 95 / 100] / 100);
        const auto worst = static_cast<unsigned>(s_work_us[frames - 1] / 100);
        std::printf("BENCH,%s,frames=%u,fps=%u.%u,work_ms=%u.%u,p95_ms=%u.%u,max_ms=%u.%u,strips=%u", scenario.name,
            static_cast<unsigned>(frames), fps / 10, fps % 10, average / 10, average % 10, p95 / 10, p95 % 10,
            worst / 10, worst % 10, static_cast<unsigned>(flushes / frames));
        constexpr std::array kStages { "sync", "copy" };
        for (size_t i = 0; i < totals.size(); ++i) {
            const auto stage = static_cast<unsigned>(totals[i] / static_cast<int64_t>(frames) / 100);
            std::printf(",%s_ms=%u.%u", kStages[i], stage / 10, stage % 10);
        }
        std::printf("\n");
    }
} // namespace

int run(int argc, char** argv) {
    long seconds = 3;
    if (argc == 2)
        seconds = std::strtol(argv[1], nullptr, 10);
    if (argc > 2 || seconds < 1 || seconds > 600) {
        std::printf("usage: bench [seconds per motion, 1-600]\n");
        return 1;
    }
    if (!display::available() || !display::lock()) {
        std::printf("The display is not ready\n");
        return 1;
    }
    auto* previous = lv_screen_active();
    lv_group_t* group = lv_group_get_default();
    lv_group_set_default(nullptr); // The encoder must not reach the benchmark's controls.
    build();
    lv_group_set_default(group);
    lv_screen_load(s_scene.screen);
    lv_display_add_event_cb(display::handle(), on_display, LV_EVENT_ALL, nullptr);
    auto* timer = lv_timer_create(on_step, 1, nullptr);
    display::unlock();

    std::printf("BENCH,start\n");
    for (const Scenario& scenario : kScenarios)
        measure(scenario, static_cast<uint32_t>(seconds) * 1000);

    while (!display::lock()) { }
    lv_timer_delete(timer);
    lv_display_remove_event_cb_with_user_data(display::handle(), on_display, nullptr);
    lv_screen_load(previous);
    lv_obj_delete(s_scene.screen);
    s_scene = { };
    display::unlock();
    std::printf("BENCH,memory,internal_free=%u,internal_low=%u,internal_block=%u,psram_free=%u\n",
        static_cast<unsigned>(heap_caps_get_free_size(MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT)),
        static_cast<unsigned>(heap_caps_get_minimum_free_size(MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT)),
        static_cast<unsigned>(heap_caps_get_largest_free_block(MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT)),
        static_cast<unsigned>(heap_caps_get_free_size(MALLOC_CAP_SPIRAM)));
    // The least stack each task has had left since boot. Compiler settings change these.
    TaskIterator_t task { };
    while (xTaskGetNext(&task) != -1)
        std::printf("BENCH,stack,%s,%u\n", pcTaskGetName(task.pxTaskHandle),
            static_cast<unsigned>(uxTaskGetStackHighWaterMark(task.pxTaskHandle)));
    std::printf("BENCH,done\n");
    return 0;
}
} // namespace mosaic::ui::benchmark
