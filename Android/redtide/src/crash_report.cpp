#include "crash_report.hpp"

#include <bit>
#include <charconv>
#include <csignal>
#include <utility>
#include <vector>

namespace redtide {
namespace {

struct Field {
    std::uint64_t number;
    unsigned wire;
    std::uint64_t integer = 0;
    std::string_view bytes;
};

bool take_varint(std::string_view& input, std::uint64_t& value) {
    value = 0;
    for (unsigned shift = 0; shift <= 63 && !input.empty(); shift += 7) {
        const auto byte = static_cast<unsigned char>(input.front());
        input.remove_prefix(1);
        if (shift == 63 && byte > 1) return false;
        value |= static_cast<std::uint64_t>(byte & 0x7f) << shift;
        if (byte < 0x80) return true;
    }
    return false;
}

template <class Visit>
bool fields(std::string_view input, Visit visit) {
    while (!input.empty()) {
        std::uint64_t tag;
        if (!take_varint(input, tag) || tag < 8 || tag > 0xffffffff) return false;
        Field field{tag >> 3, static_cast<unsigned>(tag & 7), 0, {}};
        std::uint64_t size;
        switch (field.wire) {
        case 0:
            if (!take_varint(input, field.integer)) return false;
            size = 0;
            break;
        case 1: size = 8; break;
        case 2:
            if (!take_varint(input, size)) return false;
            break;
        case 5: size = 4; break;
        default: return false;
        }
        if (size > input.size()) return false;
        if (field.wire == 2) field.bytes = input.substr(0, size);
        input.remove_prefix(size);
        visit(field);
    }
    return true;
}

std::string_view basename(std::string_view path) {
    auto slash = path.find_last_of('/');
    return slash == std::string_view::npos ? path : path.substr(slash + 1);
}

std::string quote(std::string_view value) {
    // Tombstone symbol names can contain arbitrary bytes. Keep the envelope valid ASCII JSON.
    std::string result = "\"";
    for (unsigned char c : value) {
        if (c == '\\' || c == '"') result += '\\';
        result += (c >= 32 && c < 127) ? static_cast<char>(c) : '?';
    }
    return result + '"';
}

std::string hex(std::uint64_t value) {
    char digits[16];
    const auto result = std::to_chars(digits, digits + sizeof(digits), value, 16);
    return "0x" + std::string(digits, result.ptr);
}

std::string frame_json(std::string_view frame) {
    std::uint64_t offset = 0;
    std::string_view function, file, build;
    // AOSP debuggerd/proto/tombstone.proto, BacktraceFrame. Absolute addresses are not reported.
    if (!fields(frame, [&](const Field& field) {
        if (field.number == 1 && field.wire == 0) offset = field.integer;
        if (field.number == 4 && field.wire == 2) function = field.bytes.substr(0, 384);
        if (field.number == 6 && field.wire == 2) file = basename(field.bytes).substr(0, 192);
        if (field.number == 8 && field.wire == 2) build = field.bytes.substr(0, 128);
    })) return {};
    if (file.empty() && function.empty()) return {};
    const std::string location = hex(offset);
    std::string result = "{\"filename\":" + quote(file) + ",\"function\":"
        + quote(function.empty() ? std::string(file) + "+" + location : std::string(function))
        + ",\"data\":{\"relative_pc\":" + quote(location);
    if (!build.empty()) result += ",\"build_id\":" + quote(build);
    return result + "}}";
}

}

std::string crash_envelope(std::string_view tombstone, std::string_view event_id,
                           std::string_view package, std::int64_t timestamp_ms) {
    std::uint64_t tid = 0, signal = 0;
    std::int32_t code = 0;
    std::string_view siginfo, thread, code_name;
    // Read the crashing TID first. Protobuf field order is not guaranteed.
    if (!fields(tombstone, [&](const Field& field) {
        if (field.number == 6 && field.wire == 0) tid = field.integer;
        if (field.number == 10 && field.wire == 2) siginfo = field.bytes;
    }) || !tid || !fields(siginfo, [&](const Field& field) {
        if (field.number == 1 && field.wire == 0) signal = field.integer;
        if (field.number == 3 && field.wire == 0)
            code = std::bit_cast<std::int32_t>(static_cast<std::uint32_t>(field.integer));
        if (field.number == 4 && field.wire == 2) code_name = field.bytes.substr(0, 48);
    }) || (signal != SIGSEGV && signal != SIGBUS)) return {};

    if (!fields(tombstone, [&](const Field& field) {
        if (field.number != 16 || field.wire != 2 || !thread.empty()) return;
        std::uint64_t key = 0;
        std::string_view value;
        if (fields(field.bytes, [&](const Field& entry) {
            if (entry.number == 1 && entry.wire == 0) key = entry.integer;
            if (entry.number == 2 && entry.wire == 2) value = entry.bytes;
        }) && key == tid) thread = value;
    })) return {};

    std::vector<std::string> frames;
    if (!fields(thread, [&](const Field& field) {
        if (field.number != 4 || field.wire != 2 || frames.size() >= 48) return;
        std::string frame = frame_json(field.bytes);
        if (!frame.empty()) frames.push_back(std::move(frame));
    })) return {};

    const char* name = signal == SIGSEGV ? "SIGSEGV" : "SIGBUS";
    const auto id = quote(event_id);
    const auto signal_code = std::to_string(code);
    std::string event = "{\"event_id\":" + id
        + ",\"timestamp\":" + std::to_string(static_cast<double>(timestamp_ms) / 1000)
        + ",\"platform\":\"native\",\"level\":\"fatal\",\"tags\":{\"package\":" + quote(package)
        + ",\"signal_code\":" + quote(signal_code) + "},\"exception\":{\"values\":[{\"type\":" + quote(name)
        + ",\"value\":" + quote(std::string(code_name) + " (" + signal_code + ")")
        + ",\"mechanism\":{\"type\":\"android_tombstone\",\"handled\":false,\"meta\":{\"signal\":{\"number\":"
        + std::to_string(signal) + ",\"code\":" + signal_code + ",\"name\":" + quote(name)
        + ",\"code_name\":" + quote(code_name) + "}}}";
    if (!frames.empty()) {
        event += ",\"stacktrace\":{\"frames\":[";
        for (auto it = frames.rbegin(); it != frames.rend(); ++it) {
            if (it != frames.rbegin()) event += ',';
            event += *it;
        }
        event += "]}";
    }
    event += "}]}}";
    return "{\"event_id\":" + id + "}\n{\"type\":\"event\",\"length\":"
        + std::to_string(event.size()) + "}\n" + event + "\n";
}
}
