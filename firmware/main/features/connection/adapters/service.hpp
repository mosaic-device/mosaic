#pragma once

#include "../../notifications/actions.hpp"

#include "esp_err.h"

// Keeps the device connected to the server saved during setup, from its own task: it opens
// the secure WebSocket whenever Wi-Fi is online and follows the policy's retries. It never
// opens setup or changes saved settings.
namespace mosaic::features::connection::adapters::service {

// Call once, after NVS, esp_netif_init(), esp_event_loop_create_default() and events::start(),
// and before provisioning starts Wi-Fi, so the first connection isn't missed. Repeated calls
// do nothing.
esp_err_t start();

// Any task. Hands an action request to the connection task, which sends it once paired. Its
// result, or an unknown outcome if it couldn't be sent, arrives through
// notifications::store::take_result(). False if it couldn't be queued.
bool send_action(const notifications::ActionRequest& request);

}
