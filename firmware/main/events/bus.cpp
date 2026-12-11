#include "bus.hpp"

#include "esp_log.h"
#include "freertos/FreeRTOS.h" // IWYU pragma: keep
#include "freertos/semphr.h"

#include <atomic>
#include <mutex>

ESP_EVENT_DEFINE_BASE(MOSAIC_EVENT);

namespace mosaic::events {
namespace {
    constexpr char kTag[] = "mosaic_events";
    // Human-rate events never fill the queue; a full queue means a handler is stuck.
    constexpr TickType_t kPostWait = pdMS_TO_TICKS(100);

    std::atomic<esp_event_loop_handle_t> loop = nullptr;
    // Serializes status changes so posts arrive in the order statuses were set.
    SemaphoreHandle_t status_lock = nullptr;
    std::atomic<Status> current = Status::disconnected;
    std::atomic_bool is_paired = false;
    std::mutex code_lock;
    PairingCode code;
} // namespace

esp_err_t start() {
    if (loop.load() != nullptr)
        return ESP_OK;
    status_lock = xSemaphoreCreateMutex();
    if (status_lock == nullptr)
        return ESP_ERR_NO_MEM;
    const esp_event_loop_args_t args {
        .queue_size = 16,
        .task_name = "mosaic_events",
        .task_priority = 4,
        .task_stack_size = 4096,
        .task_core_id = tskNO_AFFINITY,
    };
    esp_event_loop_handle_t created = nullptr;
    const esp_err_t err = esp_event_loop_create(&args, &created);
    if (err != ESP_OK) {
        vSemaphoreDelete(status_lock);
        status_lock = nullptr;
        return err;
    }
    loop = created;
    return ESP_OK;
}

esp_err_t subscribe(int32_t id, esp_event_handler_t handler, void* arg, esp_event_handler_instance_t* instance) {
    const esp_event_loop_handle_t target = loop.load();
    if (target == nullptr)
        return ESP_ERR_INVALID_STATE;
    return esp_event_handler_instance_register_with(target, MOSAIC_EVENT, id, handler, arg, instance);
}

esp_err_t set_status(Status status) {
    const esp_event_loop_handle_t target = loop.load();
    if (target == nullptr)
        return ESP_ERR_INVALID_STATE;
    xSemaphoreTake(status_lock, portMAX_DELAY);
    esp_err_t err = ESP_OK;
    const Status previous = current.load();
    if (status != previous) {
        // Store first so handlers that call status() see the new value.
        current = status;
        const bool was_paired = is_paired.load();
        is_paired = paired_after(was_paired, status);
        err = esp_event_post_to(target, MOSAIC_EVENT, MOSAIC_EVENT_STATUS_CHANGED, &status, sizeof(status), kPostWait);
        if (err == ESP_OK) {
            ESP_LOGI(kTag, "Status: %s", name(status));
        } else {
            current = previous;
            is_paired = was_paired;
            ESP_LOGE(kTag, "Status %s not posted: %s", name(status), esp_err_to_name(err));
        }
    }
    xSemaphoreGive(status_lock);
    return err;
}

esp_err_t post_notification(bool first) {
    const esp_event_loop_handle_t target = loop.load();
    if (target == nullptr)
        return ESP_ERR_INVALID_STATE;
    const esp_err_t err
        = esp_event_post_to(target, MOSAIC_EVENT, MOSAIC_EVENT_NOTIFICATION_RECEIVED, &first, sizeof(first), kPostWait);
    if (err == ESP_OK)
        ESP_LOGI(kTag, "Notification%s", first ? "" : " (joins others)");
    else
        ESP_LOGE(kTag, "Notification not posted: %s", esp_err_to_name(err));
    return err;
}

esp_err_t post_action_succeeded() {
    const esp_event_loop_handle_t target = loop.load();
    if (target == nullptr)
        return ESP_ERR_INVALID_STATE;
    const esp_err_t err = esp_event_post_to(target, MOSAIC_EVENT, MOSAIC_EVENT_ACTION_SUCCEEDED, nullptr, 0, kPostWait);
    if (err == ESP_OK)
        ESP_LOGI(kTag, "Action succeeded");
    else
        ESP_LOGE(kTag, "Action success not posted: %s", esp_err_to_name(err));
    return err;
}

Status status() {
    return current.load();
}

bool paired() {
    return is_paired.load();
}

void restore_paired(bool paired) {
    is_paired = paired;
}

void set_pairing_code(const PairingCode& value) {
    const std::lock_guard lock(code_lock);
    code = value;
}

PairingCode pairing_code() {
    const std::lock_guard lock(code_lock);
    return code;
}

} // namespace mosaic::events
