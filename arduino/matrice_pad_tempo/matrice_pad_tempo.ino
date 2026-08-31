#include <Keypad.h>
#include <HID-Project.h>
#include <Wire.h>
#include <Adafruit_GFX.h>
#include <Adafruit_SSD1306.h>
#include "ScrollText.h"
#include "StatusIcons.h"
#include "SerialFraming.h"
#include "RotaryEncoder.h"
#include <string.h>
#include <stdlib.h>
#include <ctype.h>
#include <stdio.h>

// ── Display layout switch ─────────────────────────────────────────────────────
// Set to 2 or 3 to select the display layout.
//
// DISPLAY_LINES 2  (default)
//   textSize 2 — large text, ~10 chars visible per row.
//   Row 0: song title   (scrolls when > ~10 chars)
//   Row 1: artist name  (scrolls when > ~10 chars)
//   Both rows fill the 32px height exactly (2 × 16px).
//   Best for quick readability from a distance.
//
// DISPLAY_LINES 3
//   textSize 1 — small text, 21 chars visible per row.
//   Rows 0–1: song title word-wrapped (static)
//   Row 2:    artist name (scrolls when > 21 chars)
//   Better for long titles that would otherwise scroll constantly.
#define DISPLAY_LINES 2

// ── OLED ──────────────────────────────────────────────────────────────────────
#define SCREEN_WIDTH  128
#define SCREEN_HEIGHT  32
#define OLED_RESET      -1
#define OLED_SDA         2
#define OLED_SCL         3
// 128px / 6px-per-char (5px glyph + 1px spacing) = 21 chars at text size 1
#define DISPLAY_CHARS_PER_LINE 21
// Bumped from 256: worst case is two ~95-char title/artist fields plus the
// bars sub-field and separators, which can approach ~290 bytes.
#define MAX_SERIAL_BUFFER     384
#define MAX_FIELD_LEN          96

// ── Version handshake ────────────────────────────────────────────────────────
// The companion sends a bare "VERSION?" line (no "||") after opening the port;
// old firmware without this block just falls through the normal parse and
// ignores it, same as any other malformed line. PROTOCOL_VERSION only bumps
// when the wire format itself (field count/order) changes; FIRMWARE_VERSION
// is diagnostic only.
#define PROTOCOL_VERSION 1
#define FIRMWARE_VERSION "1.2.0"

// ── Bar layout (BARS view) ────────────────────────────────────────────────────
// 16 bars * 8px slot (6px bar + 2px gap) = 128px, exactly fills the screen width.
#define NUM_BARS    16
#define BAR_WIDTH    6
#define BAR_GAP      2
#define BAR_SLOT    (BAR_WIDTH + BAR_GAP)
// textSize 1 (8px tall, 5px glyph + 1px spacing = 6px wide per char) for the
// elapsed/duration overlay, upper-right corner.
#define TIME_CHAR_WIDTH_PX 6

// ── Row y-positions ───────────────────────────────────────────────────────────
#if DISPLAY_LINES == 2
  // textSize 2: 16px tall chars — two rows fill 32px exactly
  #define ROW0_Y       0
  #define ROW1_Y      16
  #define CHAR_WIDTH_PX 12   // 10px glyph + 2px spacing at textSize 2
#else
  #define ROW0_Y       0
  #define ROW1_Y      10
  #define ROW2_Y      20
  #define CHAR_WIDTH_PX  6   //  5px glyph + 1px spacing at textSize 1
#endif

// ── Scroll timing ─────────────────────────────────────────────────────────────
#define SCROLL_PAUSE_MS 2000
#define SCROLL_STEP_MS    40

// ── Encoder pins ──────────────────────────────────────────────────────────────
#define ENCODER_PIN_CLK 20
#define ENCODER_PIN_DT  21
#define ENCODER_BTN     19

// ── Globals ───────────────────────────────────────────────────────────────────
EncoderState encoderState;
const unsigned long ENCODER_DEBOUNCE_MS = 10;

// Fixed-size serial receive buffer (no String/heap churn on parse).
char inputBuffer[MAX_SERIAL_BUFFER];
int  inputLen = 0;

int volume = 0;

unsigned long lastUpdateTime = 0;
const unsigned long TIMEOUT = 5000;
bool connected = false;

// ── Transient overlay state ───────────────────────────────────────────────────
// A single active "overlay" (the volume readout) replaces the current view for
// a fixed duration, then reverts. Mute has no banner -- the mute icon already
// shows that state -- and the display-mode toggle has no banner either, since
// switching the whole screen's content is its own obvious feedback.
enum OverlayKind { OVERLAY_NONE, OVERLAY_VOLUME };
OverlayKind   activeOverlay    = OVERLAY_NONE;
unsigned long overlayStart     = 0;
unsigned long overlayDurationMs = 0;

char line1[MAX_FIELD_LEN]  = "";
char line2[MAX_FIELD_LEN]  = "";   // used in 3-line mode only
char artist[MAX_FIELD_LEN] = "";

bool isMuted  = false;
bool isPaused = false;

// ── Display mode (encoder button toggles between them) ────────────────────────
enum DisplayMode { MODE_TEXT, MODE_BARS };
DisplayMode currentDisplayMode = MODE_TEXT;

int barLevels[NUM_BARS] = {0};   // each 0-100, received from the PC
int elapsedSec  = 0;             // seconds; both 0 when no WinRT timeline available
int durationSec = 0;

// ── Scroll state ──────────────────────────────────────────────────────────────
#if DISPLAY_LINES == 2
LineScroll scroll[2];   // [0] = song line   [1] = artist line
#else
LineScroll scroll[1];   // [0] = artist line only
#endif


Adafruit_SSD1306 display(SCREEN_WIDTH, SCREEN_HEIGHT, &Wire, OLED_RESET);

const byte ROWS = 2;
const byte COLS = 2;
char hexaKeys[ROWS][COLS] = {
    {'M', 'R'},
    {'P', 'F'},
};
byte rowPins[ROWS] = {14, 15};
byte colPins[COLS] = {10, 16};
Keypad customKeypad = Keypad(makeKeymap(hexaKeys), rowPins, colPins, ROWS, COLS);

int lastButtonState = HIGH;
int lastRawButton   = HIGH;
unsigned long lastDebounceTime = 0;
const int debounceDelay = 50;

// ── Drawing ───────────────────────────────────────────────────────────────────
void applyIconDimming() {
    applyIconDimming(display, isMuted || isPaused);
}

void drawMediaDisplay() {
    display.clearDisplay();
    display.setTextWrap(false);

#if DISPLAY_LINES == 2
    display.setTextSize(2);
    display.setCursor(-scroll[0].pixel, ROW0_Y);
    display.println(line1);
    display.setCursor(-scroll[1].pixel, ROW1_Y);
    display.println(artist);
#else
    display.setTextSize(1);
    display.setCursor(0, ROW0_Y);
    display.println(line1);
    display.setCursor(0, ROW1_Y);
    display.println(line2);
    display.setCursor(-scroll[0].pixel, ROW2_Y);
    display.println(artist);
#endif

    if (isMuted) {
        drawCircleIcon(display, true);
    } else if (isPaused) {
        drawCircleIcon(display, false);
    }
    display.display();
}

// Draws the 16-bar frequency graph plus an elapsed/duration readout in the
// upper-right corner (skipped when durationSec is 0 -- no WinRT timeline
// available).
void drawBars() {
    display.clearDisplay();
    for (int i = 0; i < NUM_BARS; i++) {
        int barHeightPx = (barLevels[i] * SCREEN_HEIGHT) / 100;
        if (barHeightPx > 0) {
            int x = i * BAR_SLOT;
            display.fillRect(x, SCREEN_HEIGHT - barHeightPx, BAR_WIDTH, barHeightPx, SSD1306_WHITE);
        }
    }

    if (durationSec > 0) {
        char timeText[16];
        snprintf(timeText, sizeof(timeText), "%d:%02d/%d:%02d",
                 elapsedSec / 60, elapsedSec % 60, durationSec / 60, durationSec % 60);
        int textWidthPx = (int)strlen(timeText) * TIME_CHAR_WIDTH_PX;
        int x = SCREEN_WIDTH - textWidthPx;
        if (x < 0) x = 0;
        display.setTextSize(1);
        display.setCursor(x, 0);
        display.println(timeText);
    }

    if (isMuted) {
        drawCircleIcon(display, true);
    } else if (isPaused) {
        drawCircleIcon(display, false);
    }
    display.display();
}

// Draws whichever view is currently active. All state-change handlers call
// this instead of drawMediaDisplay()/drawBars() directly, so both views stay
// live under the hood regardless of which one is on-screen.
void drawCurrentView() {
    if (currentDisplayMode == MODE_TEXT) {
        drawMediaDisplay();
    } else {
        drawBars();
    }
}

// Draws a full-screen single-line banner and marks it as the active overlay
// for durationMs. checkOverlayTimeout() reverts to drawMediaDisplay() once
// that time has elapsed. Used for the volume readout, mute/unmute banner, and
// SYS/APP mode banner — the one place their shared draw+timer boilerplate lives.
void showOverlay(OverlayKind kind, unsigned long durationMs, int textSize, int x, int y, const char *text) {
    showOverlayBanner(display, textSize, x, y, text);

    activeOverlay    = kind;
    overlayStart     = millis();
    overlayDurationMs = durationMs;
}

// ── Setup ─────────────────────────────────────────────────────────────────────
void setup() {
    delay(2000);
    Serial.begin(115200);
    delay(100);
    Consumer.begin();

    pinMode(LED_BUILTIN, OUTPUT);
    digitalWrite(LED_BUILTIN, LOW);

    pinMode(ENCODER_PIN_CLK, INPUT_PULLUP);
    pinMode(ENCODER_PIN_DT,  INPUT_PULLUP);
    pinMode(ENCODER_BTN,     INPUT_PULLUP);
    initEncoderState(encoderState, ENCODER_PIN_CLK);

    for (int i = 0; i < (int)(sizeof(scroll) / sizeof(scroll[0])); i++) {
        scroll[i] = {0, 0, 0};   // pixel=0, lastTime=0, dir=0
    }

    if (!display.begin(SSD1306_SWITCHCAPVCC, 0x3C)) {
        while (1);
    }

    display.clearDisplay();
    display.setTextSize(1);
    display.setTextColor(SSD1306_WHITE);
    display.setCursor(0, 12);
    display.println("Waiting for data...");
    display.display();

    lastUpdateTime = millis();
}

// ── Loop step handlers ─────────────────────────────────────────────────────────
// Each function owns one independent concern of loop(). They communicate only
// through the globals declared above — no parameters are passed between them.

// Reads and parses "song||artist||volume||muted||paused||bar0,...,bar15||
// elapsedSec||durationSec" lines from the PC, updating display/volume/mute/
// pause/bars/elapsed/duration state on a complete message.
void handleSerialInput() {
    while (Serial.available()) {
        char c = Serial.read();
        if (c == '\n') {
            inputBuffer[inputLen] = '\0';

            if (strcmp(inputBuffer, "VERSION?") == 0) {
                char resp[40];
                snprintf(resp, sizeof(resp), "PONG||%d||%s\n", PROTOCOL_VERSION, FIRMWARE_VERSION);
                Serial.print(resp);
                inputLen = 0;
                continue;
            }

            char *pTitle    = inputBuffer;
            char *pArtist   = nullptr;
            char *pVolume   = nullptr;
            char *pMuted    = nullptr;
            char *pPaused   = nullptr;
            char *pBars     = nullptr;
            char *pElapsed  = nullptr;
            char *pDuration = nullptr;

            char *sep1 = findSep(pTitle);
            char *sep2 = nullptr, *sep3 = nullptr, *sep4 = nullptr, *sep5 = nullptr, *sep6 = nullptr, *sep7 = nullptr;
            if (sep1) {
                *sep1 = '\0';
                pArtist = sep1 + 2;
                sep2 = findSep(pArtist);
            }
            if (sep2) {
                *sep2 = '\0';
                pVolume = sep2 + 2;
                sep3 = findSep(pVolume);
            }
            if (sep3) {
                *sep3 = '\0';
                pMuted = sep3 + 2;
                sep4 = findSep(pMuted);
            }
            if (sep4) {
                *sep4 = '\0';
                pPaused = sep4 + 2;
                sep5 = findSep(pPaused);
            }
            if (sep5) {
                *sep5 = '\0';
                pBars = sep5 + 2;
                sep6 = findSep(pBars);
            }
            if (sep6) {
                *sep6 = '\0';
                pElapsed = sep6 + 2;
                sep7 = findSep(pElapsed);
            }
            if (sep7) {
                *sep7 = '\0';
                pDuration = sep7 + 2;
            }

            if (pDuration != nullptr) {
                volume    = atoi(pVolume);
                bool newMuted  = atoi(pMuted) != 0;
                bool newPaused = atoi(pPaused) != 0;
                bool dimChanged = (newMuted || newPaused) != (isMuted || isPaused);
                isMuted  = newMuted;
                isPaused = newPaused;
                if (dimChanged) applyIconDimming();

                trimInPlace(pTitle);

#if DISPLAY_LINES == 2
                if (strcmp(pTitle, line1) != 0) {
                    strncpy(line1, pTitle, MAX_FIELD_LEN - 1);
                    line1[MAX_FIELD_LEN - 1] = '\0';
                    resetScroll(scroll[0]);
                }
                if (strcmp(pArtist, artist) != 0) {
                    strncpy(artist, pArtist, MAX_FIELD_LEN - 1);
                    artist[MAX_FIELD_LEN - 1] = '\0';
                    resetScroll(scroll[1]);
                }
#else
                splitTitleIntoLines(pTitle, line1, line2, MAX_FIELD_LEN, DISPLAY_CHARS_PER_LINE);
                if (strcmp(pArtist, artist) != 0) {
                    strncpy(artist, pArtist, MAX_FIELD_LEN - 1);
                    artist[MAX_FIELD_LEN - 1] = '\0';
                    resetScroll(scroll[0]);
                }
#endif

                char *token = strtok(pBars, ",");
                for (int i = 0; i < NUM_BARS && token != nullptr; i++) {
                    int level = atoi(token);
                    if (level < 0) level = 0;
                    if (level > 100) level = 100;
                    barLevels[i] = level;
                    token = strtok(nullptr, ",");
                }
                elapsedSec  = atoi(pElapsed);
                durationSec = atoi(pDuration);

                if (activeOverlay == OVERLAY_NONE) {
                    drawCurrentView();
                }

                connected      = true;
                lastUpdateTime = millis();
            }

            inputLen = 0;
        } else {
            if (inputLen < MAX_SERIAL_BUFFER - 1) {
                inputBuffer[inputLen++] = c;
            }
        }
    }
}

// Debounces the encoder's push-button and toggles between the TEXT and BARS
// views on each confirmed press. No banner -- swapping the whole screen's
// content is its own obvious feedback, and any overlay in progress is
// dropped since it was drawn over the view being switched away from.
void handleDisplayModeButton() {
    int reading = digitalRead(ENCODER_BTN);
    if (reading != lastRawButton) {
        lastDebounceTime = millis();
        lastRawButton = reading;
    }
    if ((millis() - lastDebounceTime) > debounceDelay) {
        if (reading == LOW && lastButtonState == HIGH) {
            wakeIdleBlank(display);
            currentDisplayMode = (currentDisplayMode == MODE_TEXT) ? MODE_BARS : MODE_TEXT;
            activeOverlay = OVERLAY_NONE;
            drawCurrentView();
        }
        lastButtonState = reading;
    }
}

// Reads the rotary encoder, sends a system volume-up/down HID key, and shows
// a transient "Vol: NN%" readout over whichever view is currently active.
void handleEncoderRotation() {
    bool clockwise;
    if (tickEncoder(encoderState, ENCODER_PIN_CLK, ENCODER_PIN_DT, ENCODER_DEBOUNCE_MS, clockwise)) {
        wakeIdleBlank(display);
        Consumer.write(clockwise ? MEDIA_VOLUME_UP : MEDIA_VOLUME_DOWN);

        char overlayText[16];
        snprintf(overlayText, sizeof(overlayText), "Vol: %d%%", volume);
        showOverlay(OVERLAY_VOLUME, 1000, 2, 10, 8, overlayText);
    }
}

// Clears the volume overlay once its duration has elapsed, and restores
// whichever view was active.
void checkOverlayTimeout() {
    if (activeOverlay != OVERLAY_NONE && (millis() - overlayStart > overlayDurationMs)) {
        activeOverlay = OVERLAY_NONE;
        drawCurrentView();
    }
}

// Advances the song/artist marquee scroll and redraws only when a step moved.
// Skipped entirely in BARS mode (nothing to scroll), while a transient volume
// overlay is on screen, or before the first PC message has ever arrived.
void handleScrollTick() {
    if (currentDisplayMode != MODE_TEXT) return;
    if (connected && activeOverlay == OVERLAY_NONE) {
        bool redraw = false;
#if DISPLAY_LINES == 2
        redraw |= tickScroll(scroll[0], (int)strlen(line1)  * CHAR_WIDTH_PX, SCREEN_WIDTH, SCROLL_PAUSE_MS, SCROLL_STEP_MS);
        redraw |= tickScroll(scroll[1], (int)strlen(artist) * CHAR_WIDTH_PX, SCREEN_WIDTH, SCROLL_PAUSE_MS, SCROLL_STEP_MS);
#else
        redraw |= tickScroll(scroll[0], (int)strlen(artist) * CHAR_WIDTH_PX, SCREEN_WIDTH, SCROLL_PAUSE_MS, SCROLL_STEP_MS);
#endif
        if (redraw) drawMediaDisplay();
    }
}

// Declares the PC connection lost after TIMEOUT ms of silence and shows a
// "No connection" screen. Cleared again as soon as a valid message arrives
// (see handleSerialInput(), which sets connected = true).
void checkSerialTimeout() {
    if (connected && (millis() - lastUpdateTime > TIMEOUT)) {
        connected = false;
        display.clearDisplay();
        display.setTextSize(1);
        display.setCursor(0, 0);
        display.println("No connection");
        display.setCursor(0, 16);
        display.println("Awaiting update...");
        display.display();
    }
}

// Scans the 2x2 media keypad. Mute is handled locally (banner + HID mute key);
// prev/play-pause/next are sent as plain HID consumer keys with no Arduino-side
// state to track — the PC's own player reports the resulting state back on the
// next serial update.
void handleKeypad() {
    if (customKeypad.getKeys()) {
        for (int i = 0; i < LIST_MAX; i++) {
            Key k = customKeypad.key[i];
            if (k.kstate == PRESSED) {
                wakeIdleBlank(display);
                switch (k.kchar) {
                    case 'M':
                        isMuted = !isMuted;
                        applyIconDimming();
                        Consumer.write(MEDIA_VOLUME_MUTE);
                        if (activeOverlay == OVERLAY_NONE) drawCurrentView();
                        break;
                    case 'R': Consumer.write(MEDIA_PREVIOUS);   break;
                    case 'P': Consumer.write(MEDIA_PLAY_PAUSE); break;
                    case 'F': Consumer.write(MEDIA_NEXT);       break;
                }
            }
        }
    }
}

// ── Main loop ─────────────────────────────────────────────────────────────────
// Order matters: checkOverlayTimeout() must run after the handlers that can
// raise an overlay, and before handleScrollTick()/checkSerialTimeout() so a
// just-cleared overlay doesn't suppress a redraw those steps would otherwise
// trigger.
void loop() {
    handleSerialInput();
    handleDisplayModeButton();
    handleEncoderRotation();
    checkOverlayTimeout();
    handleScrollTick();
    checkSerialTimeout();
    handleKeypad();
    checkPeriodicInversion(display);
    checkIdleBlank(display, isMuted || isPaused);
}

