#include "vz_json.h"

#include <cctype>
#include <cmath>
#include <cstdio>
#include <sstream>
#include <stdexcept>

namespace vz {
namespace {

struct Parser {
    const std::string& text;
    size_t i = 0;
    std::string error;

    explicit Parser(const std::string& t) : text(t) {}

    void skip() {
        while (i < text.size() && std::isspace(static_cast<unsigned char>(text[i])))
            ++i;
    }

    bool eat(char c) {
        skip();
        if (i < text.size() && text[i] == c) {
            ++i;
            return true;
        }
        return false;
    }

    Json parse_value() {
        skip();
        if (i >= text.size()) {
            error = "JSON 提前結束";
            return {};
        }
        char c = text[i];
        if (c == '{')
            return parse_object();
        if (c == '[')
            return parse_array();
        if (c == '"')
            return parse_string();
        if (c == 't' || c == 'f')
            return parse_bool();
        if (c == 'n')
            return parse_null();
        return parse_number();
    }

    Json parse_object() {
        Json v;
        v.type = Json::Type::Object;
        ++i;
        skip();
        if (eat('}'))
            return v;
        while (true) {
            skip();
            if (i >= text.size() || text[i] != '"') {
                error = "JSON 物件鍵必須是字串";
                return {};
            }
            Json key = parse_string();
            if (!error.empty())
                return {};
            if (!eat(':')) {
                error = "JSON 物件缺少冒號";
                return {};
            }
            v.o[key.s] = parse_value();
            if (!error.empty())
                return {};
            skip();
            if (eat('}'))
                return v;
            if (!eat(',')) {
                error = "JSON 物件缺少逗號";
                return {};
            }
        }
    }

    Json parse_array() {
        Json v;
        v.type = Json::Type::Array;
        ++i;
        skip();
        if (eat(']'))
            return v;
        while (true) {
            v.a.push_back(parse_value());
            if (!error.empty())
                return {};
            skip();
            if (eat(']'))
                return v;
            if (!eat(',')) {
                error = "JSON 陣列缺少逗號";
                return {};
            }
        }
    }

    Json parse_string() {
        Json v;
        v.type = Json::Type::String;
        ++i;
        while (i < text.size()) {
            char c = text[i++];
            if (c == '"')
                return v;
            if (c == '\\' && i < text.size()) {
                char e = text[i++];
                switch (e) {
                    case '"':
                    case '\\':
                    case '/':
                        v.s.push_back(e);
                        break;
                    case 'b':
                        v.s.push_back('\b');
                        break;
                    case 'f':
                        v.s.push_back('\f');
                        break;
                    case 'n':
                        v.s.push_back('\n');
                        break;
                    case 'r':
                        v.s.push_back('\r');
                        break;
                    case 't':
                        v.s.push_back('\t');
                        break;
                    case 'u':
                        if (i + 4 <= text.size()) {
                            unsigned code = 0;
                            for (int k = 0; k < 4; ++k) {
                                char h = text[i++];
                                code <<= 4;
                                if (h >= '0' && h <= '9')
                                    code |= static_cast<unsigned>(h - '0');
                                else if (h >= 'a' && h <= 'f')
                                    code |= static_cast<unsigned>(h - 'a' + 10);
                                else if (h >= 'A' && h <= 'F')
                                    code |= static_cast<unsigned>(h - 'A' + 10);
                            }
                            if (code < 0x80) {
                                v.s.push_back(static_cast<char>(code));
                            } else if (code < 0x800) {
                                v.s.push_back(static_cast<char>(0xC0 | (code >> 6)));
                                v.s.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                            } else {
                                v.s.push_back(static_cast<char>(0xE0 | (code >> 12)));
                                v.s.push_back(static_cast<char>(0x80 | ((code >> 6) & 0x3F)));
                                v.s.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                            }
                        }
                        break;
                    default:
                        v.s.push_back(e);
                        break;
                }
            } else {
                v.s.push_back(c);
            }
        }
        error = "JSON 字串未結束";
        return {};
    }

    Json parse_bool() {
        Json v;
        v.type = Json::Type::Bool;
        if (text.compare(i, 4, "true") == 0) {
            v.b = true;
            i += 4;
            return v;
        }
        if (text.compare(i, 5, "false") == 0) {
            v.b = false;
            i += 5;
            return v;
        }
        error = "JSON 布林值無效";
        return {};
    }

    Json parse_null() {
        Json v;
        if (text.compare(i, 4, "null") == 0) {
            i += 4;
            return v;
        }
        error = "JSON null 無效";
        return {};
    }

    Json parse_number() {
        Json v;
        v.type = Json::Type::Number;
        size_t start = i;
        if (i < text.size() && (text[i] == '-' || text[i] == '+'))
            ++i;
        while (i < text.size() && (std::isdigit(static_cast<unsigned char>(text[i])) || text[i] == '.' ||
                                   text[i] == 'e' || text[i] == 'E' || text[i] == '+' || text[i] == '-'))
            ++i;
        if (start == i) {
            error = "JSON 數字無效";
            return {};
        }
        try {
            v.n = std::stod(text.substr(start, i - start));
        } catch (...) {
            error = "JSON 數字無法解析";
        }
        return v;
    }
};

const Json kNull{};

}  // namespace

const Json& Json::get(const std::string& key) const {
    if (type != Type::Object)
        return kNull;
    auto it = o.find(key);
    return it == o.end() ? kNull : it->second;
}

std::string Json::get_string(const std::string& key, const std::string& fallback) const {
    const Json& v = get(key);
    if (v.type == Type::String)
        return v.s;
    if (v.type == Type::Number) {
        std::ostringstream os;
        os << v.n;
        return os.str();
    }
    return fallback;
}

double Json::get_number(const std::string& key, double fallback) const {
    const Json& v = get(key);
    if (v.type == Type::Number)
        return v.n;
    if (v.type == Type::Bool)
        return v.b ? 1.0 : 0.0;
    if (v.type == Type::String) {
        try {
            return std::stod(v.s);
        } catch (...) {
            return fallback;
        }
    }
    return fallback;
}

int Json::get_int(const std::string& key, int fallback) const {
    return static_cast<int>(std::llround(get_number(key, fallback)));
}

bool Json::get_bool(const std::string& key, bool fallback) const {
    const Json& v = get(key);
    if (v.type == Type::Bool)
        return v.b;
    if (v.type == Type::Number)
        return v.n != 0;
    return fallback;
}

Json Json::parse(const std::string& text, std::string& error) {
    Parser p(text);
    Json v = p.parse_value();
    error = p.error;
    return v;
}

std::string json_finite(const std::string& json, const char* replacement) {
    const auto letter = [](char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); };
    const auto lower = [](char c) { return (c >= 'A' && c <= 'Z') ? static_cast<char>(c + 32) : c; };
    std::string out;
    size_t copied = 0;
    size_t i = 0;
    while (i < json.size()) {
        const char c = json[i];
        if (c == '"') {
            for (++i; i < json.size() && json[i] != '"'; ++i)
                if (json[i] == '\\')
                    ++i;
            ++i;
            continue;
        }
        if (c >= '0' && c <= '9') {
            // 整段數字一次略過，避免把 1e5 的 e 當成文字。
            while (i < json.size() && (letter(json[i]) || (json[i] >= '0' && json[i] <= '9') ||
                                       json[i] == '.' || json[i] == '+' || json[i] == '-'))
                ++i;
            continue;
        }
        const size_t word = (c == '-' || c == '+') ? i + 1 : i;
        std::string head;
        for (size_t k = word; k < word + 3 && k < json.size(); ++k)
            head += lower(json[k]);
        if (head != "nan" && head != "inf") {
            ++i;
            if (letter(c))
                while (i < json.size() && letter(json[i]))
                    ++i;
            continue;
        }
        size_t end = word;
        while (end < json.size() && letter(json[end]))
            ++end;
        if (end < json.size() && json[end] == '(') {
            const size_t close = json.find(')', end);
            if (close != std::string::npos)
                end = close + 1;
        }
        out.append(json, copied, i - copied).append(replacement);
        copied = i = end;
    }
    return copied == 0 ? json : out.append(json, copied, std::string::npos);
}

std::string json_escape(const std::string& s) {
    std::string o;
    o.reserve(s.size() + 8);
    for (unsigned char c : s) {
        switch (c) {
            case '"':
                o += "\\\"";
                break;
            case '\\':
                o += "\\\\";
                break;
            case '\n':
                o += "\\n";
                break;
            case '\r':
                o += "\\r";
                break;
            case '\t':
                o += "\\t";
                break;
            default:
                if (c < 0x20) {
                    char buf[8];
                    std::snprintf(buf, sizeof(buf), "\\u%04x", c);
                    o += buf;
                } else {
                    o.push_back(static_cast<char>(c));
                }
                break;
        }
    }
    return o;
}

std::string Json::dump() const {
    std::ostringstream os;
    switch (type) {
        case Type::Null:
            os << "null";
            break;
        case Type::Bool:
            os << (b ? "true" : "false");
            break;
        case Type::Number:
            os << n;
            break;
        case Type::String:
            os << '"' << json_escape(s) << '"';
            break;
        case Type::Array: {
            os << '[';
            for (size_t i = 0; i < a.size(); ++i) {
                if (i)
                    os << ',';
                os << a[i].dump();
            }
            os << ']';
            break;
        }
        case Type::Object: {
            os << '{';
            bool first = true;
            for (const auto& kv : o) {
                if (!first)
                    os << ',';
                first = false;
                os << '"' << json_escape(kv.first) << "\":" << kv.second.dump();
            }
            os << '}';
            break;
        }
    }
    return os.str();
}

}  // namespace vz
