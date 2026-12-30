#pragma once

#include <map>
#include <string>
#include <vector>

namespace vz {

/// 極簡 JSON 值，只支援本 DLL 組態所需的物件／陣列／字串／數字／布林。
struct Json {
    enum class Type { Null, Bool, Number, String, Array, Object };

    Type type = Type::Null;
    bool b = false;
    double n = 0;
    std::string s;
    std::vector<Json> a;
    std::map<std::string, Json> o;

    bool is_null() const { return type == Type::Null; }
    bool has(const std::string& key) const { return type == Type::Object && o.find(key) != o.end(); }

    const Json& get(const std::string& key) const;
    std::string get_string(const std::string& key, const std::string& fallback = "") const;
    double get_number(const std::string& key, double fallback = 0) const;
    int get_int(const std::string& key, int fallback = 0) const;
    bool get_bool(const std::string& key, bool fallback = false) const;

    static Json parse(const std::string& text, std::string& error);
    std::string dump() const;
};

std::string json_escape(const std::string& s);

/// 以 ostream 直接輸出 double 時，NaN／Infinity 會變成 nan、-nan(ind)、inf，不是合法 JSON。
/// 把字串以外的這類數值換成 replacement；規則與 C# 的 VzJsonSafe.Sanitize 相同。
std::string json_finite(const std::string& json, const char* replacement = "null");

}  // namespace vz
