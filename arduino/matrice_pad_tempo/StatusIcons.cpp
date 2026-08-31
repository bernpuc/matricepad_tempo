#include "StatusIcons.h"

void drawCircleIcon(Adafruit_SSD1306 &display, bool isMute) {
    display.fillCircle(64, 16, 15, SSD1306_WHITE);
    // Thin black ring inset from the outer edge, breaking up the flat white
    // disc with a bit of definition.
    display.drawCircle(64, 16, 14, SSD1306_BLACK);
    if (isMute) {
        // Speaker body
        display.fillRect(50, 13, 5, 7, SSD1306_BLACK);
        // Speaker cone (horn)
        display.fillTriangle(54, 13, 54, 20, 62, 24, SSD1306_BLACK);
        display.fillTriangle(54, 13, 62,  8, 62, 24, SSD1306_BLACK);
        // X mark (two thick diagonal lines each)
        display.drawLine(65, 12, 72, 20, SSD1306_BLACK);
        display.drawLine(66, 12, 73, 20, SSD1306_BLACK);
        display.drawLine(65, 20, 72, 12, SSD1306_BLACK);
        display.drawLine(66, 20, 73, 12, SSD1306_BLACK);
    } else {
        // Paused: solid right-pointing play arrow
        display.fillTriangle(76, 16, 58, 6, 58, 26, SSD1306_BLACK);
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

void showOverlayBanner(Adafruit_SSD1306 &display, int textSize, int x, int y, const char *text) {
    display.clearDisplay();
    display.setTextSize(textSize);
    display.setCursor(x, y);
    display.println(text);
    display.display();
}
