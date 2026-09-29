#include "LineReader.h"

LineReader::Result LineReader::poll() {
    if (_ready) { _len = 0; _ready = false; }   // previous line consumed
    while (_stream.available()) {
        char c = _stream.read();
        if (c == '\r') continue;
        if (c == '\n') {
            _buf[_len] = '\0';
            if (_len == 0) continue;              // ignore blank lines
            _ready = true;
            return LINE_READY;
        }
        if (_len >= _size - 1) {
            _len = 0;
            return LINE_OVERFLOW;
        }
        _buf[_len++] = c;
    }
    return NONE;
}
