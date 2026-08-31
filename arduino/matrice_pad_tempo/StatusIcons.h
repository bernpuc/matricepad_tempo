#pragma once
#include <Adafruit_SSD1306.h>

// Full-screen circle glyph (mute/pause) and the transient text banner used for
// volume/mute/mode overlays. Callers own the overlay's active/duration state —
// these functions only draw a frame.

// Draws the 30px status circle centered at (64, 16): a mute glyph (speaker +
// X) when isMute is true, or a solid play-triangle (paused) otherwise.
void drawCircleIcon(Adafruit_SSD1306 &display, bool isMute);

// Dims the display contrast while muted or paused, both so the circle reads
// as a clear cue and to reduce OLED burn-in from the icon's solid full-
// brightness fill sitting static on screen for long stretches.
void applyIconDimming(Adafruit_SSD1306 &display, bool dim);

// Anti-burn-in maintenance: call every loop() iteration. On a fixed interval,
// briefly inverts the whole display (SSD1306_INVERTDISPLAY) for a short pulse
// then reverts. Inverting swaps which pixels are lit for that pulse, evening
// out cumulative on-time between normally-lit and normally-dark areas of the
// panel over the long run. Independent of mute/pause state -- runs whenever
// the sketch is alive, regardless of what's on screen.
void checkPeriodicInversion(Adafruit_SSD1306 &display);

// Clears the screen and draws a single line of text at the given size/cursor,
// then pushes the frame. Used for volume readouts and mute/mode banners.
void showOverlayBanner(Adafruit_SSD1306 &display, int textSize, int x, int y, const char *text);
