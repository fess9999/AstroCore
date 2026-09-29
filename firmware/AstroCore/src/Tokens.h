#pragma once
#include <Arduino.h>
#include <stdlib.h>
#include <string.h>

// Splits a command line in place on spaces. Case-insensitive keyword matching.
struct Tokens {
    static const uint8_t MAX = 8;
    char*   v[MAX];
    uint8_t n = 0;

    explicit Tokens(char* buf) {
        char* p = buf;
        while (*p && n < MAX) {
            while (*p == ' ') p++;
            if (!*p) break;
            v[n++] = p;
            while (*p && *p != ' ') p++;
            if (*p) *p++ = '\0';
        }
    }

    bool  is(uint8_t i, const char* s) const { return i < n && strcasecmp(v[i], s) == 0; }
    long  asLong(uint8_t i, long def = 0) const { return i < n ? atol(v[i]) : def; }
    float asFloat(uint8_t i, float def = 0.0f) const { return i < n ? (float)atof(v[i]) : def; }
};
