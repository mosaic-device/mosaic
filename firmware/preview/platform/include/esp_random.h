#pragma once
#include <cstddef>
#include <cstdint>
// Random bytes from the host, as the device's hardware generator gives.
void esp_fill_random(void* buffer, size_t length);
uint32_t esp_random();
