#pragma once
// AstroCore — shared firmware helpers for the Astro DIY devices.
//
// Protocol conventions every device follows (the C# side is AstroCore.Serial.LineSerialPort):
//   * 115200 8N1, lines end in CRLF (println)
//   * on boot:            "<TAG>:READY"
//   * IDENTIFY         -> "<TAG>:<version>"
//   * failures         -> "ERROR:<reason>"
//   * unsolicited telemetry uses its own prefix so the host can route it away from replies
//   * several values in one line: KEY:value fields joined by '|', UPPER_SNAKE keys, "nan" for
//     a missing reading, e.g. "IDLE|X:120|Y:-40" or "T MS:2025|NARROW_DIE:26.59". Hosts parse
//     by key (AstroCore.Serial.LineFields), so fields can be added without breaking them
#include "LineReader.h"
#include "Tokens.h"
