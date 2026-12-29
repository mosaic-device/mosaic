#include "rotation.hpp"

#include <atomic>

#include "driver/ppa.h"
#include "esp_heap_caps.h"
#include "freertos/FreeRTOS.h"
#include "freertos/semphr.h"
#include "sdkconfig.h"

// The display adapter rotates each strip with a blocking PPA call and offers no other way, so
// the linker sends that call here (see main/CMakeLists.txt).
extern "C" esp_err_t __real_ppa_do_scale_rotate_mirror(ppa_client_handle_t client, const ppa_srm_oper_config_t* config);

namespace mosaic::drivers::rotation {
namespace {
    constexpr size_t kAlignment = CONFIG_CACHE_L2_CACHE_LINE_SIZE;

    lv_display_t* s_display = nullptr;
    SemaphoreHandle_t s_done = nullptr;
    // LVGL task only.
    bool s_registered = false;
    bool s_running = false;

    std::atomic_uint32_t s_started { 0 };
    std::atomic_uint32_t s_finished { 0 };

    bool on_done(ppa_client_handle_t, ppa_event_data_t*, void*) {
        s_finished.fetch_add(1, std::memory_order_relaxed);
        BaseType_t woken = pdFALSE;
        xSemaphoreGiveFromISR(s_done, &woken);
        return woken == pdTRUE;
    }
    void finish() {
        if (s_running)
            xSemaphoreTake(s_done, portMAX_DELAY);
        s_running = false;
    }
    esp_err_t rotate(ppa_client_handle_t client, const ppa_srm_oper_config_t* config) {
        if (!s_display)
            return __real_ppa_do_scale_rotate_mirror(client, config);
        if (!s_registered) {
            const ppa_event_callbacks_t callbacks { .on_trans_done = on_done };
            const esp_err_t err = ppa_client_register_event_callbacks(client, &callbacks);
            if (err != ESP_OK)
                return err;
            s_registered = true;
        }
        // The strip before this one. Once it is done its buffer is free, and that is the
        // buffer LVGL draws into as soon as this call returns.
        finish();
        ppa_srm_oper_config_t next = *config;
        next.mode = PPA_TRANS_MODE_NON_BLOCKING;
        const esp_err_t err = __real_ppa_do_scale_rotate_mirror(client, &next);
        if (err != ESP_OK)
            return err;
        s_started.fetch_add(1, std::memory_order_relaxed);
        s_running = true;
        // After the last strip the adapter completes the frame buffer and shows it.
        if (lv_display_flush_is_last(s_display))
            finish();
        return ESP_OK;
    }
} // namespace

esp_err_t start(lv_display_t* display) {
    if (s_display)
        return ESP_ERR_INVALID_STATE;
    lv_draw_buf_t* first = lv_display_get_buf_active(display);
    if (!first || !first->data)
        return ESP_ERR_INVALID_STATE;
    if (!s_done)
        s_done = xSemaphoreCreateBinary();
    void* second = heap_caps_aligned_alloc(kAlignment, first->data_size, MALLOC_CAP_INTERNAL | MALLOC_CAP_DMA);
    if (!s_done || !second) {
        heap_caps_free(second);
        return ESP_ERR_NO_MEM;
    }
    lv_display_set_buffers(display, first->data, second, first->data_size, LV_DISPLAY_RENDER_MODE_PARTIAL);
    s_display = display;
    return ESP_OK;
}
Counts counts() {
    return { s_started.load(std::memory_order_relaxed), s_finished.load(std::memory_order_relaxed) };
}
} // namespace mosaic::drivers::rotation

extern "C" esp_err_t __wrap_ppa_do_scale_rotate_mirror(
    ppa_client_handle_t client, const ppa_srm_oper_config_t* config) {
    return mosaic::drivers::rotation::rotate(client, config);
}
