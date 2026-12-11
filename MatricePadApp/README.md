# Matrice Pad Tempo Companion

This app feeds your Matrice Pad Tempo's screen — now-playing song/artist, volume, and the frequency bar graph — by watching what Windows is playing and sending it to the device over USB.

## What to expect

- **Starts automatically** right after you install it, and again every time you log in.
- **No window, no taskbar icon, no system tray icon.** It runs silently in the background — this is expected, not a bug.
- **During a Discord, Zoom, Teams, Skype, or Slack call**, the Panel shows "Voice Call" instead of song/artist info, so it doesn't keep displaying whatever was playing before the call started.

## Stopping and starting it

Use the Start Menu, under **Matrice Pad Tempo Companion**:

- **Stop Matrice Pad Tempo Companion**: turns it off, and keeps it off, even after you sign out or restart. You'll see a confirmation.
- **Start Matrice Pad Tempo Companion**: turns it back on. It then starts automatically at every sign-in again.

Neither needs administrator rights.

> **Why not just "End task"?** The companion restarts itself within 5 minutes if it stops unexpectedly. That way a crash or a glitch never leaves your Pad stuck on "Waiting for data...". A plain "End task" in Task Manager looks like one of those glitches, so the companion comes back. Use **Stop** instead.

Reinstalling or upgrading turns it back on.

## Checking/updating the Panel's firmware

A separate tool handles this — look for **"Matrice Pad Tempo Firmware Updater"** in your Start Menu, under **Matrice Pad Tempo Companion**. Unlike the companion app above, it opens a normal window: click **Check Firmware Version** to see whether your Panel's firmware is current, and if an update is available, click **Update Firmware Now** to flash it. It temporarily pauses the companion app while it's running and restarts it automatically when done — nothing is flashed without you explicitly confirming it first.

## Removing it completely

Use **Settings → Apps** (or Control Panel → **Programs and Features**) and uninstall **Matrice Pad Tempo Companion**. This removes the app, the Firmware Updater, its Start Menu shortcut, the scheduled task, and installed files.

## What it reads, and what it doesn't send

To know what's playing, the companion looks at:
- media info Windows already shares (the "now playing" title and artist),
- the titles of windows belonging to apps currently playing sound,
- your system volume and mute state,
- the audio being played, used only to draw the frequency bars.

All of it stays on your PC. It goes only to your Pad over the USB cable. The companion never uses the network, and song titles aren't written to its log files.

## Troubleshooting

Logs are written to `%APPDATA%\MatricePad\logs\`. If the Pad's screen isn't updating, that's the first place to check. Make sure you haven't stopped the companion (see "Stopping and starting it" above). Choosing **Start** is harmless if it's already running.
