using System.Text;

namespace MatricePadApp.Models;

public record SerialPacket(
    string Song,
    string Artist,
    int Volume,
    bool IsMuted,
    bool Paused,
    int[] BarLevels,
    int ElapsedSec,
    int DurationSec)
{
    /// <summary>
    /// Mirrors MAX_FIELD_LEN - 1 in matrice_pad_tempo.ino: the firmware keeps at
    /// most this many characters of each text field anyway.
    /// </summary>
    public const int MaxTextFieldLength = 95;

    // Worst case with both text fields at the cap stays well under the
    // firmware's 383-character receive buffer (MAX_SERIAL_BUFFER - 1); past
    // that the firmware silently drops the line's tail, can't find the last
    // fields, and ignores the whole packet -- the Panel then times out to
    // "Waiting for data..." even though the PC is sending.

    public string Encode() =>
        $"{SanitizeTextField(Song)}||{SanitizeTextField(Artist)}||{Volume}||{(IsMuted ? 1 : 0)}||{(Paused ? 1 : 0)}||{string.Join(',', BarLevels)}||{ElapsedSec}||{DurationSec}\n";

    /// <summary>
    /// Makes media text safe for the line-based, "||"-delimited wire format.
    /// Titles come from whatever a web page or player reports, so they can
    /// contain anything: '|' would shift every later field, a newline would
    /// split the packet in two, and other control characters have no business
    /// on a 128x32 OLED. Expects input already reduced to ASCII
    /// (<see cref="Text.AsciiSanitizer"/>).
    /// </summary>
    public static string SanitizeTextField(string text)
    {
        var sb = new StringBuilder(Math.Min(text.Length, MaxTextFieldLength + 3));
        var lastWasSpace = true; // also trims leading whitespace
        foreach (var raw in text)
        {
            var c = raw switch
            {
                '|' => '/',
                < ' ' or (char)0x7F => ' ',
                _ => raw,
            };

            if (c == ' ')
            {
                if (lastWasSpace)
                {
                    continue;
                }

                lastWasSpace = true;
            }
            else
            {
                lastWasSpace = false;
            }

            sb.Append(c);
        }

        var cleaned = sb.ToString().TrimEnd();
        return cleaned.Length <= MaxTextFieldLength
            ? cleaned
            : cleaned[..(MaxTextFieldLength - 3)].TrimEnd() + "...";
    }
}
