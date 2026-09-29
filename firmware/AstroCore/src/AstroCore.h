#pragma once
// AstroCore — shared firmware helpers for the Astro DIY devices.
//
// Protocol conventions every device follows (the C# side is AstroCore.Serial.LineSerialPort):
//   * 115200 8N1, lines end in CRLF (println)
//   * on boot:            "<TAG>:READY"
//   * IDENTIFY         -> "<TAG>:<version>"
//   * failures         -> "ERROR:<reason>"
//   * unsolicited telemetry uses its own prefix so the host can route it away from replies
#include "LineReader.h"
#include "Tokens.h"
