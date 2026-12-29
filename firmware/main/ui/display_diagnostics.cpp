#include <atomic>
#include <cstdint>

#include "../drivers/rotation.hpp"
#include "esp_log.h"

namespace {
std::atomic_uint32_t buffer_wait_started { 0 };
std::atomic_uint32_t buffer_wait_finished { 0 };
} // namespace

// The adapter's private function takes and returns pointers; keep the diagnostic
// hook opaque rather than depending on its internal header or struct layout.
extern "C" void* __real_display_bridge_pipeline_wait_free_buf(void* pipeline);

extern "C" void* __wrap_display_bridge_pipeline_wait_free_buf(void* pipeline) {
    buffer_wait_started.fetch_add(1, std::memory_order_relaxed);
    void* const result = __real_display_bridge_pipeline_wait_free_buf(pipeline);
    buffer_wait_finished.fetch_add(1, std::memory_order_relaxed);
    return result;
}

namespace mosaic::ui {
void log_display_diagnostics() {
    const auto rotations = drivers::rotation::counts();
    ESP_LOGE("mosaic_display", "Refresh stalled: PPA started=%lu finished=%lu; buffer wait entered=%lu returned=%lu",
        static_cast<unsigned long>(rotations.started), static_cast<unsigned long>(rotations.finished),
        static_cast<unsigned long>(buffer_wait_started.load()),
        static_cast<unsigned long>(buffer_wait_finished.load()));
}
} // namespace mosaic::ui
