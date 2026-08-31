#include "StatusIcons.h"

void drawCircleIcon(Adafruit_SSD1306 &display, bool isMute) {
    // Outline ring instead of a solid disc -- the previous fillCircle was the
    // single largest static-brightness area driving OLED burn-in risk.
    display.drawCircle(64, 16, 15, SSD1306_WHITE);
    display.drawCircle(64, 16, 14, SSD1306_WHITE);
    if (isMute) {
        // Speaker body (outline)
        display.drawRect(50, 13, 5, 7, SSD1306_WHITE);
        // Speaker cone (horn, outline)
        display.drawTriangle(54, 13, 54, 20, 62, 24, SSD1306_WHITE);
        display.drawTriangle(54, 13, 62,  8, 62, 24, SSD1306_WHITE);
        // X mark (already thin lines, not a solid fill)
        display.drawLine(65, 12, 72, 20, SSD1306_WHITE);
        display.drawLine(66, 12, 73, 20, SSD1306_WHITE);
        display.drawLine(65, 20, 72, 12, SSD1306_WHITE);
        display.drawLine(66, 20, 73, 12, SSD1306_WHITE);
    } else {
        // Paused: outline right-pointing play arrow
        display.drawTriangle(76, 16, 58, 6, 58, 26, SSD1306_WHITE);
    }
}

void applyIconDimming(Adafruit_SSD1306 &display, bool dim) {
    display.ssd1306_command(SSD1306_SETCONTRAST);
    display.ssd1306_command(dim ? 10 : 255);
}

// Pulse a brief inversion every INVERT_CYCLE_MS, held for INVERT_PULSE_MS.
static const unsigned long INVERT_CYCLE_MS = 10UL * 60UL * 1000UL;  // 10 minutes
static const unsigned long INVERT_PULSE_MS = 1500UL;                // 1.5 seconds

void checkPeriodicInversion(Adafruit_SSD1306 &display) {
    static unsigned long lastToggle = 0;
    static bool inverted = false;
    unsigned long now = millis();

    if (!inverted && now - lastToggle >= INVERT_CYCLE_MS) {
        display.invertDisplay(true);
        inverted = true;
        lastToggle = now;
    } else if (inverted && now - lastToggle >= INVERT_PULSE_MS) {
        display.invertDisplay(false);
        inverted = false;
        lastToggle = now;
    }
}

// After this much continuous dim (muted/paused) time, blank the panel
// outright rather than leaving even a dimmed icon lit indefinitely.
static const unsigned long IDLE_BLANK_MS = 5UL * 60UL * 1000UL;  // 5 minutes

static unsigned long s_dimSince = 0;
static bool s_dimArmed = false;
static bool s_blanked  = false;

void checkIdleBlank(Adafruit_SSD1306 &display, bool dimActive) {
    if (!dimActive) {
        s_dimArmed = false;
        if (s_blanked) {
            display.ssd1306_command(SSD1306_DISPLAYON);
            s_blanked = false;
        }
        return;
    }

    unsigned long now = millis();
    if (!s_dimArmed) {
        s_dimSince = now;
        s_dimArmed = true;
        return;
    }

    if (!s_blanked && now - s_dimSince >= IDLE_BLANK_MS) {
        display.ssd1306_command(SSD1306_DISPLAYOFF);
        s_blanked = true;
    }
}

void wakeIdleBlank(Adafruit_SSD1306 &display) {
    if (s_blanked) {
        display.ssd1306_command(SSD1306_DISPLAYON);
        s_blanked = false;
    }
    s_dimSince = millis();
    s_dimArmed = true;
}

void showOverlayBanner(Adafruit_SSD1306 &display, int textSize, int x, int y, const char *text) {
    display.clearDisplay();
    display.setTextSize(textSize);
    display.setCursor(x, y);
    display.println(text);
    display.display();
}
