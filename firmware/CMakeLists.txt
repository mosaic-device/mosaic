cmake_minimum_required(VERSION 3.21)

# ESP-IDF 5.5.4 / ESP32-P4: keep the application in C++23; vendor components remain C.
set(CMAKE_CXX_STANDARD 23)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

# ESP-IDF can't build one image for P4 revisions below v3.0 and v3.0 and above.
set(MOSAIC_CHIP_REVISION v1 CACHE STRING "ESP32-P4 revision to build for: v1 (below v3.0) or v3 (v3.0 and above)")
set_property(CACHE MOSAIC_CHIP_REVISION PROPERTY STRINGS v1 v3)
if(NOT MOSAIC_CHIP_REVISION MATCHES "^v[13]$")
    message(FATAL_ERROR "MOSAIC_CHIP_REVISION must be v1 or v3, not '${MOSAIC_CHIP_REVISION}'")
endif()
set(SDKCONFIG_DEFAULTS
    "${CMAKE_CURRENT_LIST_DIR}/sdkconfig.defaults"
    "${CMAKE_CURRENT_LIST_DIR}/sdkconfig.defaults.chip-${MOSAIC_CHIP_REVISION}")

include("${CMAKE_CURRENT_LIST_DIR}/tokens.cmake")

include($ENV{IDF_PATH}/tools/cmake/project.cmake)
project(device_firmware)

# Values already in sdkconfig win over the defaults, so an sdkconfig made for the other
# revision would silently keep it.
if(CONFIG_ESP32P4_SELECTS_REV_LESS_V3)
    set(configured_revision v1)
else()
    set(configured_revision v3)
endif()
if(NOT configured_revision STREQUAL MOSAIC_CHIP_REVISION)
    idf_build_get_property(sdkconfig SDKCONFIG)
    message(FATAL_ERROR
        "${sdkconfig} is set up for ESP32-P4 ${configured_revision}, but MOSAIC_CHIP_REVISION is "
        "${MOSAIC_CHIP_REVISION}. Build each revision in its own build directory and sdkconfig; "
        "see firmware/README.md#chip-revisions.")
endif()
