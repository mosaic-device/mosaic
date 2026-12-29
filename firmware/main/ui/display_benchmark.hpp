#pragma once
namespace mosaic::ui::benchmark {
// Console command: runs fixed motions on a screen of its own and prints how fast the display
// kept up, then returns to the screen that was showing. Built only with MOSAIC_DISPLAY_BENCHMARK.
int run(int argc, char** argv);
}
