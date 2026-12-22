#pragma once

#include <cstdint>
#include <string>
#include <string_view>

namespace redtide {

// Builds a Sentry envelope from the crashing thread in an Android tombstone.
// An empty string means the record is malformed or not SIGSEGV/SIGBUS.
std::string crash_envelope(std::string_view tombstone, std::string_view event_id,
                           std::string_view package, std::int64_t timestamp_ms);

}
