#pragma once
#include <Arduino.h>

// Non-blocking line assembler over a Stream. Call poll() from loop(); it returns
// LINE_READY once a full line is in line() (NUL-terminated, CR stripped).
class LineReader {
public:
    enum Result : int8_t { NONE = 0, LINE_READY = 1, LINE_OVERFLOW = -1 };

    LineReader(Stream& stream, char* buf, uint8_t size)
        : _stream(stream), _buf(buf), _size(size), _len(0) {}

    Result poll();
    char*   line()   { return _buf; }
    uint8_t length() const { return _len; }

private:
    Stream&  _stream;
    char*    _buf;
    uint8_t  _size;
    uint8_t  _len;
    bool     _ready = false;
};
