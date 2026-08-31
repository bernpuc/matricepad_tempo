#pragma once
#include <Adafruit_SSD1306.h>

// Full-screen circle glyph (mute/pause) and the transient text banner used for
// volume/mute/mode overlays. Callers own the overlay's active/duration state —
// these functions only draw a frame.

// Draws the 30px status circle centered at (64, 16): a mute glyph (speaker +
// X) when isMute is true, or a play-triangle (paused) otherwise. Outline-only
// (not solid-filled) to minimize the icon's lit pixel area -- it can sit
// static on screen for long stretches, and a solid fill was a much larger
// contributor to OLED burn-in risk than an outline of the same shape.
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

// Anti-burn-in maintenance: call every loop() iteration with the current
// muted-or-paused state. Once that state has held continuously for
// IDLE_BLANK_MS, turns the panel fully off (SSD1306_DISPLAYOFF) rather than
// just dimming -- a fully-off panel can't burn in at all. Turns back on and
// resets the idle timer the instant dimActive goes false (playback resumes
// or unmuted); GDDRAM contents are unaffected by DISPLAYOFF, so the next
// normal draw+display() call after waking renders correctly.
void checkIdleBlank(Adafruit_SSD1306 &display, bool dimActive);

// Wakes the panel immediately if idle-blanked and restarts the idle timer.
// Call from user-input handlers (encoder rotation, encoder button, keypad)
// so touching the device always brings the display back even mid-pause.
void wakeIdleBlank(Adafruit_SSD1306 &display);

// Clears the screen and draws a single line of text at the given size/cursor,
// then pushes the frame. Used for volume readouts and mute/mode banners.
void showOverlayBanner(Adafruit_SSD1306 &display, int textSize, int x, int y, const char *text);
