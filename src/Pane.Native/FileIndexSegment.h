// 文件名索引的一段（不可变）：后缀数组 + 预先算好的前 64 名。
//
// 逐个名字扫描（Everything 一类的做法）每次查询都要读完所有名字；这里把每个名字的每个后缀排好序，
// 任何子串对应后缀数组里连续的一段。命中很多的子串（后缀树里出现次数 >= LargeNode 的结点）在建索引时
// 就算好每个分类的数量和前 ListSize 名，查询时查表；命中少的直接读那一小段。
// 所以查询时间和文件总数基本无关。
//
// 排序和 FileRanking 的规则一致：名字完全相同 > 开头 > 词首 > 中间，杂项目录降权 150 分（见 Band），
// 同一档里路径浅、名字短、最近改过的在前（文档编号就是这个次序）。
#pragma once
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <emmintrin.h>
#include <intrin.h>
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <memory>
#include <stdexcept>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

namespace fileindex {
using u8 = std::uint8_t; using u16 = std::uint16_t; using u32 = std::uint32_t; using u64 = std::uint64_t; using i64 = std::int64_t;

constexpr u32 Categories = 12, FolderCategory = 1;
constexpr u32 ListSize = 64;        // 预先算好的名次数；界面一页 50，多出的留给已删除的文件
constexpr u32 LargeNode = 256;      // 出现次数到这个数就预先算
constexpr u32 LayerNode = 64, GraveNode = 16;      // base 之后的小层放得下更多结点：分别用于带名单的和只计数的
constexpr u32 WideNode = 16384;     // 到这个数再按分类各算一份
constexpr u32 MaxDocs = 1u << 25;
constexpr u32 None = 0xffffffff;

// 档位：和 FileRanking 的 tier * 100 - 150（杂项目录）的先后一致；同档内的加减分不超过 45，不会跨档。
enum Band : u32 { Exact, Prefix, ExactClutter, Word, PrefixClutter, Middle, WordClutter, MiddleClutter };
constexpr u32 entry(u32 band, u32 doc, u32 category) { return band << 29 | doc << 4 | category; }
constexpr u32 docOf(u32 e) { return e >> 4 & (MaxDocs - 1); }
constexpr u32 bandOf(u32 e) { return e >> 29; }
constexpr u32 categoryOf(u32 e) { return e & 15; }
constexpr u32 toExact(u32 e) { return bandOf(e) == Prefix ? e & 0x1fffffff : bandOf(e) == PrefixClutter ? (e & 0x1fffffff) | (u32)ExactClutter << 29 : e; }

// ---------------- 大小写 ----------------

struct CaseTable {
    std::vector<wchar_t> lower, upper;
    CaseTable() : lower(65536), upper(65536) {
        std::vector<wchar_t> all(65536);
        for (u32 i = 0; i < 65536; i++) all[i] = lower[i] = upper[i] = static_cast<wchar_t>(i);
        // 0 和代理区不参与映射
        LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_LOWERCASE, &all[1], 0xd7ff, &lower[1], 0xd7ff, nullptr, nullptr, 0);
        LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_UPPERCASE, &all[1], 0xd7ff, &upper[1], 0xd7ff, nullptr, nullptr, 0);
        LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_LOWERCASE, &all[0xe000], 0x2000, &lower[0xe000], 0x2000, nullptr, nullptr, 0);
        LCMapStringEx(LOCALE_NAME_INVARIANT, LCMAP_UPPERCASE, &all[0xe000], 0x2000, &upper[0xe000], 0x2000, nullptr, nullptr, 0);
    }
    static int bytes(wchar_t c) { return c < 0x80 ? 1 : c < 0x800 ? 2 : 3; }
    // 只折叠能原样还原、编码长度不变的字符，这样一位标记就能还原原名。
    bool folds(wchar_t c) const { wchar_t l = lower[c]; return l != c && upper[l] == c && bytes(l) == bytes(c); }
};
inline const CaseTable& cases() { static const CaseTable table; return table; }

inline void encode(std::string& out, u32 c) {
    if (c < 0x80) out += static_cast<char>(c);
    else if (c < 0x800) { out += static_cast<char>(0xc0 | c >> 6); out += static_cast<char>(0x80 | (c & 63)); }
    else if (c < 0x10000) { out += static_cast<char>(0xe0 | c >> 12); out += static_cast<char>(0x80 | (c >> 6 & 63)); out += static_cast<char>(0x80 | (c & 63)); }
    else { out += static_cast<char>(0xf0 | c >> 18); out += static_cast<char>(0x80 | (c >> 12 & 63)); out += static_cast<char>(0x80 | (c >> 6 & 63)); out += static_cast<char>(0x80 | (c & 63)); }
}
// 折叠成小写的 WTF-8（落单的代理项照样编码，NTFS 允许这种名字）；upper 记录哪些字节位置原来是大写。
inline void fold(const wchar_t* s, size_t n, std::string& out, std::vector<u32>* upper = nullptr) {
    const auto& table = cases();
    for (size_t i = 0; i < n; i++) {
        u32 c = s[i];
        if (c >= 0xd800 && c < 0xdc00 && i + 1 < n && s[i + 1] >= 0xdc00 && s[i + 1] < 0xe000) { c = 0x10000 + ((c - 0xd800) << 10) + (s[++i] - 0xdc00); }
        else if (table.folds(static_cast<wchar_t>(c))) { if (upper) upper->push_back(static_cast<u32>(out.size())); c = table.lower[c]; }
        encode(out, c);
    }
}
inline bool continuation(char c) { return (static_cast<u8>(c) & 0xc0) == 0x80; }
inline bool testBit(const u8* bits, size_t i) { return bits[i >> 3] >> (i & 7) & 1; }
inline void setBit(u8* bits, size_t i) { bits[i >> 3] |= static_cast<u8>(1 << (i & 7)); }
inline size_t unfold(const char* s, size_t n, const u8* bits, size_t at, wchar_t* out) {
    const auto& table = cases();
    size_t k = 0;
    for (size_t i = 0; i < n;) {
        u8 a = static_cast<u8>(s[i]);
        u32 c; int bytes;
        if (a < 0x80) { c = a; bytes = 1; }
        else if (a < 0xe0) { c = (a & 31u) << 6 | (s[i + 1] & 63u); bytes = 2; }
        else if (a < 0xf0) { c = (a & 15u) << 12 | (s[i + 1] & 63u) << 6 | (s[i + 2] & 63u); bytes = 3; }
        else { c = (a & 7u) << 18 | (s[i + 1] & 63u) << 12 | (s[i + 2] & 63u) << 6 | (s[i + 3] & 63u); bytes = 4; }
        if (c >= 0x10000) { out[k++] = static_cast<wchar_t>(0xd800 + ((c - 0x10000) >> 10)); out[k++] = static_cast<wchar_t>(0xdc00 + (c & 0x3ff)); }
        else out[k++] = testBit(bits, at + i) ? table.upper[c] : static_cast<wchar_t>(c);
        i += bytes;
    }
    return k;
}
// 第 at 字节开始的字符是不是词首：前面是空白或分隔符，或者小写后面跟大写。start 是名字的起点（at > start）。
inline bool wordStart(const char* text, const u8* bits, size_t start, size_t at) {
    u8 before = static_cast<u8>(text[at - 1]);
    if (before < 0x80) {
        switch (before) {
        case ' ': case '\t': case '-': case '_': case '.': case '(': case ')': case '[': case ']': case '{': case '}': case '+': case '@': case '#': case ',': return true;
        }
        return before >= 'a' && before <= 'z' && testBit(bits, at) && !testBit(bits, at - 1);
    }
    if (at - start >= 3) {
        const char* p = text + at - 3;
        if (!memcmp(p, "\xef\xbc\x8c", 3) || !memcmp(p, "\xe3\x80\x81", 3) || !memcmp(p, "\xe3\x80\x80", 3)) return true;
    }
    return false;
}

// 相邻两个、三个字节的组合出现过没有：不可能命中的查询不用扫
struct Grams {
    static constexpr u32 Most = 8192;      // 名字再多就几乎全占满了，不再登记，一律当作可能有
    u64 two[128]{}, three[512]{}; u32 names = 0;
    static u32 slot(const char* p) { return (static_cast<u8>(p[0]) * 0x9e5u ^ static_cast<u8>(p[1]) * 0x3d1u) & 8191; }
    static u32 slot3(const char* p) { return ((static_cast<u8>(p[0]) | static_cast<u8>(p[1]) << 8 | static_cast<u32>(static_cast<u8>(p[2])) << 16) * 0x9e3779b1u) >> 17; }
    void add(const char* s, u32 n) {
        if (names++ >= Most) return;
        for (u32 i = 0; i + 1 < n; i++) { u32 k = slot(s + i); two[k >> 6] |= 1ull << (k & 63); }
        for (u32 i = 0; i + 2 < n; i++) { u32 k = slot3(s + i); three[k >> 6] |= 1ull << (k & 63); }
    }
    bool may(const char* s, u32 n) const {
        if (names > Most) return true;
        if (n == 2) { u32 k = slot(s); return two[k >> 6] >> (k & 63) & 1; }
        for (u32 i = 0; i + 2 < n; i++) { u32 k = slot3(s + i); if (!(three[k >> 6] >> (k & 63) & 1)) return false; }
        return true;
    }
};

// ---------------- 建索引的输入；也是还没并入索引的那一小批改动 ----------------

struct Docs {
    std::string text;                 // 折叠后的名字，每个后面一个 0
    std::vector<u8> bits;             // 原来是大写的位置
    std::vector<u32> start;           // 每个名字的起点
    std::vector<u64> id, parent;      // NTFS 文件编号
    std::vector<i64> size, time;
    std::vector<u8> category, place;  // place：低 7 位是层数，最高位表示在杂项目录里
    std::vector<u32> scratch; Grams grams;

    bool may(const char* s, u32 n) const { return grams.may(s, n); }
    u32 count() const { return static_cast<u32>(start.size()); }
    u32 length(u32 i) const { return static_cast<u32>((i + 1 < start.size() ? start[i + 1] : text.size()) - start[i] - 1); }
    const char* name(u32 i) const { return text.data() + start[i]; }
    void finishName(u32 at) { bits.resize(text.size() / 8 + 1); for (u32 p : scratch) setBit(bits.data(), p); start.push_back(at); grams.add(text.data() + at, static_cast<u32>(text.size()) - at); text += '\0'; }
    void add(const wchar_t* s, size_t n, u64 file, u64 folder, i64 bytes, i64 modified, u32 kind, u8 where) {
        u32 at = static_cast<u32>(text.size());
        scratch.clear(); fold(s, n, text, &scratch); finishName(at);
        id.push_back(file); parent.push_back(folder); size.push_back(bytes); time.push_back(modified);
        category.push_back(static_cast<u8>(kind)); place.push_back(where);
    }
    void addFolded(const char* s, size_t n, const u8* from, size_t bit, u64 file, u64 folder, i64 bytes, i64 modified, u32 kind, u8 where) {
        u32 at = static_cast<u32>(text.size());
        scratch.clear(); for (size_t i = 0; i < n; i++) if (testBit(from, bit + i)) scratch.push_back(static_cast<u32>(at + i));
        text.append(s, n); finishName(at);
        id.push_back(file); parent.push_back(folder); size.push_back(bytes); time.push_back(modified);
        category.push_back(static_cast<u8>(kind)); place.push_back(where);
    }
    void reserve(size_t docs, size_t chars) {
        text.reserve(chars); start.reserve(docs); id.reserve(docs); parent.reserve(docs); size.reserve(docs); time.reserve(docs); category.reserve(docs); place.reserve(docs);
    }
};

// 分数：和 FileRanking 相同的加减项（层数、名字长度、最近改过），小的在前；高 8 位是分数，低 8 位是名字长度。
inline u16 staticRank(u8 place, u32 characters, i64 modified, i64 now) {
    constexpr i64 day = 864000000000;
    i64 age = now - modified;
    int recent = modified <= 0 ? 0 : age <= day ? 10 : age <= 7 * day ? 6 : age <= 30 * day ? 3 : 0;
    int cost = 4 * std::min<int>(10, place & 127) + static_cast<int>(std::min<u32>(characters, 40)) + 20 - 2 * recent;
    return static_cast<u16>(cost << 8 | std::min<u32>(characters, 255));
}
inline u32 characters(const char* s, u32 n) { u32 k = 0; for (u32 i = 0; i < n; i++) k += !continuation(s[i]); return k; }
inline i64 fixedClock = 0;      // 测试用：不为 0 时当作现在的时间
inline i64 now() { if (fixedClock) return fixedClock; FILETIME t; GetSystemTimeAsFileTime(&t); return static_cast<i64>(t.dwHighDateTime) << 32 | t.dwLowDateTime; }

// ---------------- 存储：文件映射；没有路径时用页面文件 ----------------

#ifdef FILEINDEX_TRACE
inline std::atomic<bool> failStorage{ false };      // 测试：模拟磁盘满
#endif
class Storage {
    struct View { HANDLE map; u8* data; u64 at, size; };
    HANDLE file = INVALID_HANDLE_VALUE;
    std::vector<View> views;
public:
    std::wstring path;
    Storage() = default;
    Storage(const Storage&) = delete; Storage& operator=(const Storage&) = delete;
    ~Storage() { close(); }
    void close() {
        for (auto& v : views) { UnmapViewOfFile(v.data); CloseHandle(v.map); }
        views.clear();
        if (file != INVALID_HANDLE_VALUE) { CloseHandle(file); file = INVALID_HANDLE_VALUE; }
    }
    void create(const std::wstring& name, bool temporary) {
        path = name;
        if (name.empty()) return;
        file = CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE | DELETE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, CREATE_ALWAYS,
            temporary ? FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE : FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) throw std::runtime_error("index file");
    }
    u8* extend(u64 size) {
#ifdef FILEINDEX_TRACE
        if (failStorage) throw std::runtime_error("injected");
#endif
        u64 at = views.empty() ? 0 : (views.back().at + views.back().size + 65535) & ~65535ull;
        u64 end = file == INVALID_HANDLE_VALUE ? size : at + size;
        View v{ CreateFileMappingW(file, nullptr, PAGE_READWRITE, static_cast<DWORD>(end >> 32), static_cast<DWORD>(end), nullptr), nullptr, at, size };
        if (!v.map) throw std::runtime_error("index size");
        u64 from = file == INVALID_HANDLE_VALUE ? 0 : at;
        v.data = static_cast<u8*>(MapViewOfFile(v.map, FILE_MAP_WRITE, static_cast<DWORD>(from >> 32), static_cast<DWORD>(from), static_cast<SIZE_T>(size)));
        if (!v.data) { CloseHandle(v.map); throw std::runtime_error("index view"); }
        views.push_back(v);
        return v.data;
    }
    // 没有锁定的范围调用 VirtualUnlock 会把页移出工作集
    void unload() const { if (file != INVALID_HANDLE_VALUE) for (auto& v : views) VirtualUnlock(v.data, static_cast<SIZE_T>(v.size)); }
    u64 bytes() const { return views.empty() ? 0 : views.back().at + views.back().size; }
    // 写完后换成只读映射：建索引时碰过的页不再算进工作集。
    const u8* reopen() {
        if (file == INVALID_HANDLE_VALUE) return nullptr;
        for (auto& v : views) { FlushViewOfFile(v.data, 0); UnmapViewOfFile(v.data); CloseHandle(v.map); }
        views.clear(); FlushFileBuffers(file);
        return mapWhole();
    }
    const u8* open(const std::wstring& name) {
        path = name;
        file = CreateFileW(name.c_str(), GENERIC_READ | DELETE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        return file == INVALID_HANDLE_VALUE ? nullptr : mapWhole();
    }
    const u8* mapWhole() {
        LARGE_INTEGER n{}; if (!GetFileSizeEx(file, &n) || n.QuadPart < 4096) return nullptr;
        HANDLE map = CreateFileMappingW(file, nullptr, PAGE_READONLY, 0, 0, nullptr);
        if (!map) return nullptr;
        auto data = static_cast<u8*>(MapViewOfFile(map, FILE_MAP_READ, 0, 0, 0));
        if (!data) { CloseHandle(map); return nullptr; }
        views.push_back({ map, data, 0, static_cast<u64>(n.QuadPart) });
        return data;
    }
};

// ---------------- 段 ----------------

struct Node { u32 l, r, lists; u8 relevant, recent; u16 depth; u32 wide; u32 counts[Categories]; };
struct Wide { u32 lists[Categories * 2]; u8 sizes[Categories * 2]; };
struct ShortKey { u64 text; u32 node, pad; };

enum Section { Text, Bits, Start, Rank, Kind, Place, Parent, ParentId, Size, Time, Ids, IdDocs, IdIndex, Suffixes, Entries, Pairs, Samples, NameOrder, RecentOrder, SectionsA,
               Nodes = SectionsA, Lists, Wides, ShortKeys, RangeKeys, NameKeys, SectionCount };
struct Header {
    char magic[8]; u32 version, docs, suffixes, textBytes;
    u32 nodes, lists, wides, shortMask, rangeMask, nameMask, names, complete;
    u64 journal; i64 usn, built; u64 categoryHash, volume, rootId, fileBytes;
    u64 at[SectionCount];
};
constexpr char Magic[8] = { 'P','A','N','E','F','I','D','X' };
constexpr u32 FormatVersion = 5;      // 格式或跟进改动的规则变了就加一：旧索引可能不完整，打开时作废重建

inline u64 load(const char* p) { u64 v; memcpy(&v, p, 8); return v; }
inline u64 zeroBytes(u64 v) { return (v - 0x0101010101010101ull) & ~v & 0x8080808080808080ull; }
// 后缀的前 8 字节，大端；名字结束后的字节当 0。
inline u64 suffixKey(const char* p) {
    u64 v = load(p);
    if (u64 z = zeroBytes(v)) { unsigned long bit; _BitScanForward64(&bit, z); v &= bit < 8 ? 0 : (1ull << (bit - 7)) - 1; }
    return _byteswap_uint64(v);
}
inline u32 commonPrefix(const char* a, const char* b, u32 from) {
    for (u32 n = from;; n += 8) {
        u64 x = load(a + n), d = x ^ load(b + n), z = zeroBytes(x);
        if (!(d | z)) continue;
        unsigned long i = 64, j = 64;
        if (d) _BitScanForward64(&i, d);
        if (z) _BitScanForward64(&j, z);
        return n + std::min(i, j) / 8;
    }
}
inline u64 mix(u64 h) { h ^= h >> 32; h *= 0x9e3779b97f4a7c15ull; h ^= h >> 29; h *= 0xbf58476d1ce4e5b9ull; return h ^ h >> 32; }
inline u64 hashName(const char* s, u32 n) {
    u64 h = 0x2545f4914f6cdd1dull ^ n;
    while (n >= 8) { h = mix(h ^ load(s)); s += 8; n -= 8; }
    u64 tail = 0; memcpy(&tail, s, n);
    return mix(h ^ tail);
}

struct Range { u32 l = 0, r = 0; const Node* node = nullptr; u32 size() const { return r - l; } };

class Segment {
public:
    Storage storage;
    Header header{};
    const char* text = nullptr; const u8* bits = nullptr; const u32* start = nullptr; const u16* rank = nullptr; const u8* kind = nullptr; const u8* place = nullptr;
    const u32* parent = nullptr; const u64* parentId = nullptr; const i64* size = nullptr; const i64* time = nullptr;
    const u64* ids = nullptr; const u32* idDocs = nullptr; const u32* idIndex = nullptr;
    const u32* suffixes = nullptr; const u32* entries = nullptr; const u32* pairs = nullptr; const u64* samples = nullptr; const u32* nameOrder = nullptr; const u32* recentOrder = nullptr;
    const Node* nodes = nullptr; const u32* lists = nullptr; const Wide* wides = nullptr; const ShortKey* shortKeys = nullptr; const u32* rangeKeys = nullptr; const u64* nameKeys = nullptr;
    // 已删除（或被更新的版本取代）的文件：唯一会变的部分，由外面的锁保护
    std::vector<u64> dead; u32 deadCount = 0;
    u32 nodeFrom = LargeNode; bool ranked = true;      // 结点从出现几次开始有；有没有名单（graves 只计数）
    std::unordered_map<u32, std::vector<u32>> patches; u32 patchedAt = 0;      // 见 Volume::patch

    u32 count() const { return header.docs; }
    u32 length(u32 d) const { return start[d + 1] - start[d] - 1; }
    const char* name(u32 d) const { return text + start[d]; }
    u64 id(u32 d) const { return ids[idIndex[d]]; }
    bool isDead(u32 d) const { return dead[d >> 6] >> (d & 63) & 1; }
    void kill(u32 d) { dead[d >> 6] |= 1ull << (d & 63); deadCount++; }

    template<class F> void findId(u64 value, F&& f) const {
        for (const u64* p = std::lower_bound(ids, ids + header.docs, value); p < ids + header.docs && *p == value; ++p) f(idDocs[p - ids]);
    }

    void attach(const u8* a, const u8* b) {
        auto at = [&](int s) { return (s < SectionsA ? a : b) + (header.at[s] - (s < SectionsA ? 0 : bias)); };
        text = reinterpret_cast<const char*>(at(Text)); bits = at(Bits); start = reinterpret_cast<const u32*>(at(Start)); rank = reinterpret_cast<const u16*>(at(Rank));
        kind = at(Kind); place = at(Place); parent = reinterpret_cast<const u32*>(at(Parent)); parentId = reinterpret_cast<const u64*>(at(ParentId));
        size = reinterpret_cast<const i64*>(at(Size)); time = reinterpret_cast<const i64*>(at(Time)); ids = reinterpret_cast<const u64*>(at(Ids));
        idDocs = reinterpret_cast<const u32*>(at(IdDocs)); idIndex = reinterpret_cast<const u32*>(at(IdIndex)); suffixes = reinterpret_cast<const u32*>(at(Suffixes));
        entries = reinterpret_cast<const u32*>(at(Entries)); pairs = reinterpret_cast<const u32*>(at(Pairs)); samples = reinterpret_cast<const u64*>(at(Samples));
        recentOrder = reinterpret_cast<const u32*>(at(RecentOrder)); nameOrder = reinterpret_cast<const u32*>(at(NameOrder)); nodes = reinterpret_cast<const Node*>(at(Nodes)); lists = reinterpret_cast<const u32*>(at(Lists));
        wides = reinterpret_cast<const Wide*>(at(Wides)); shortKeys = reinterpret_cast<const ShortKey*>(at(ShortKeys)); rangeKeys = reinterpret_cast<const u32*>(at(RangeKeys));
        nameKeys = reinterpret_cast<const u64*>(at(NameKeys));
    }
    u64 bias = 0;
    // 编号就是按名次排的，所以名次是编号的阶梯函数：几十 KB 的表就能查，不用每个文件读一次内存
    std::vector<u32> stepStart, stepIndex; std::vector<u16> stepRank;
    // 每 64 个采样键再抽一个：整张表留在处理器缓存里，二分的前十来步不用等内存
    static constexpr u32 TopStep = 64; std::vector<u64> tops;
    void makeSteps() {
        tops.resize(header.suffixes ? (header.suffixes + 15) / 16 / TopStep + 1 : 0); for (size_t i = 0; i < tops.size(); i++) tops[i] = i * TopStep * 16 < header.suffixes ? samples[i * TopStep] : ~0ull;
        stepStart.clear(); stepRank.clear(); stepIndex.assign(header.docs / 256 + 2, 0);
        for (u32 d = 0; d < header.docs; d++) {
            if (!d || rank[d] != rank[d - 1]) { stepStart.push_back(d); stepRank.push_back(rank[d]); }
            if (!(d & 255)) stepIndex[d >> 8] = static_cast<u32>(stepStart.size() - 1);
        }
        stepStart.push_back(None);
    }
    u16 rankOf(u32 d) const { u32 i = stepIndex[d >> 8]; while (stepStart[i + 1] <= d) i++; return stepRank[i]; }

    bool open(const std::wstring& file) {
        const u8* data = storage.open(file);
        if (!data) return false;
        memcpy(&header, data, sizeof header);
        if (memcmp(header.magic, Magic, 8) || header.version != FormatVersion || header.complete != 1 || header.fileBytes != storage.bytes()) return false;
        bias = 0; attach(data, data); makeSteps(); dead.assign(header.docs / 64 + 1, 0); deadCount = 0;
        return true;
    }

    // ---------------- 查找 ----------------

    int compare(u32 suffix, const char* q, u32 m, u32 from) const {   // 后缀的前 m 字节和 q 比
        const char* p = text + suffixes[suffix];
        for (u32 i = from; i < m; i++) { int d = static_cast<u8>(p[i]) - static_cast<u8>(q[i]); if (d) return d; }
        return 0;
    }
    // 几层要一起查时，先把每层第一步要读的地方同时取进缓存，等一次内存而不是等好几次
    void prepare(const char* q, u32 m, u64 nameHash) const {
        if (!header.suffixes || !m) return;
        if (m <= 8 && header.nodes) { char head[8]{}; memcpy(head, q, m); _mm_prefetch(reinterpret_cast<const char*>(shortKeys + (static_cast<u32>(mix(_byteswap_uint64(load(head)))) & header.shortMask)), _MM_HINT_T0); }
        if (m > 1) _mm_prefetch(reinterpret_cast<const char*>(pairs + (static_cast<u32>(static_cast<u8>(q[0])) << 8 | static_cast<u8>(q[1]))), _MM_HINT_T0);
        if (nameHash) _mm_prefetch(reinterpret_cast<const char*>(nameKeys + (static_cast<u32>(nameHash) & header.nameMask)), _MM_HINT_T0);
    }
    Range find(const char* q, u32 m) const {
        Range range;
        if (!header.suffixes || !m) return range;
        u64 key = 0;
        { char head[8]{}; memcpy(head, q, std::min(m, 8u)); key = _byteswap_uint64(load(head)); }
        if (m <= 8 && header.nodes) {
            for (u32 h = static_cast<u32>(mix(key)) & header.shortMask; shortKeys[h].node != None; h = (h + 1) & header.shortMask)
                if (shortKeys[h].text == key) { range.node = nodes + shortKeys[h].node; _mm_prefetch(reinterpret_cast<const char*>(range.node) + 64, _MM_HINT_T0); range.l = range.node->l; range.r = range.node->r; return range; }
        }
        u32 first = static_cast<u8>(q[0]);
        if (m == 1) { range.l = pairs[first << 8]; range.r = pairs[(first + 1) << 8]; return range; }
        u32 pair = first << 8 | static_cast<u8>(q[1]);
        u32 lo = pairs[pair], hi = pairs[pair + 1];
        if (lo == hi) return range;
        if (m == 2) { range.l = lo; range.r = hi; return range; }
        u64 top = m >= 8 ? key : key | (~0ull >> (8 * m));
        // 每 16 个后缀存一个 8 字节的键：先在键里二分，再在 16 个以内收尾
        auto lessKey = [&](u64 k, u32 j, bool upper) {      // 第 j 个样本（键是 k）在界限左边
            if (upper) { if (k != top || m <= 8) return k <= top; return compare(j * 16, q, m, 8) <= 0; }
            if (k != key || m <= 8) return k < key;
            return compare(j * 16, q, m, 8) < 0;
        };
        auto less = [&](u32 j, bool upper) { return lessKey(samples[j], j, upper); };
        auto search = [&](u32 a, u32 b, bool upper) {
            if (b - a > TopStep) {
                u32 ta = (a + TopStep - 1) / TopStep, tb = (b - 1) / TopStep + 1;      // 落在 [a, b) 里的稀疏键
                while (ta < tb) { u32 mid = (ta + tb) / 2; if (lessKey(tops[mid], mid * TopStep, upper)) ta = mid + 1; else tb = mid; }
                b = std::min(b, ta * TopStep); if (ta) a = std::max(a, (ta - 1) * TopStep);
                for (u32 i = a; i < b; i += 8) _mm_prefetch(reinterpret_cast<const char*>(samples + i), _MM_HINT_T0);
            }
            while (a < b) { u32 mid = (a + b) / 2; if (less(mid, upper)) a = mid + 1; else b = mid; } return a; };
        u32 sa = (lo + 15) / 16, sb = (hi + 15) / 16;
        u32 lj = search(sa, sb, false), step = 1;
        // 长的查询命中很少，右边界就在左边界附近：从左边界往外倍增，不从整段二分
        while (lj + step < sb && less(lj + step, true)) step *= 2;
        u32 uj = search(lj + step / 2, std::min(sb, lj + step), true);
        auto block = [&](u32 j, u32& a, u32& b) { a = std::max(lo, j ? (j - 1) * 16 + 1 : 0); b = std::min(hi, j * 16); if (a > b) a = b; };
        u32 la, lb, ua, ub; block(lj, la, lb); block(uj, ua, ub);
        _mm_prefetch(reinterpret_cast<const char*>(entries + la), _MM_HINT_T0);
        for (u32 i = la; i < lb; i++) _mm_prefetch(text + suffixes[i] + 2, _MM_HINT_T0);
        if (uj != lj) for (u32 i = ua; i < ub; i++) _mm_prefetch(text + suffixes[i] + 2, _MM_HINT_T0);
        while (la < lb) { u32 mid = (la + lb) / 2; if (compare(mid, q, m, 2) < 0) la = mid + 1; else lb = mid; }
        ua = std::max(ua, la); ub = std::max(ub, ua);
        while (ua < ub) { u32 mid = (ua + ub) / 2; if (compare(mid, q, m, 2) <= 0) ua = mid + 1; else ub = mid; }
        range.l = la; range.r = ua;
        if (m > 8 && range.size() >= nodeFrom && header.nodes) {
            u64 want = static_cast<u64>(range.l) << 32 | range.r;
            for (u32 h = static_cast<u32>(mix(want)) & header.rangeMask; rangeKeys[h] != None; h = (h + 1) & header.rangeMask) {
                const Node& n = nodes[rangeKeys[h]];
                if (n.l == range.l && n.r == range.r) { range.node = &n; break; }
            }
        }
        return range;
    }
    // 名字和 q 完全相同的文件，按名次先后
    // 每个文件要读三四处互不相邻的内存：十六个一批，先一起取进缓存再逐个核对
    template<class F> void exact(const char* q, u32 m, F&& f) const {
        if (!header.docs) return;
        auto fetch = [](const void* p) { _mm_prefetch(static_cast<const char*>(p), _MM_HINT_T0); };
        u64 hash = hashName(q, m); u32 tag = static_cast<u32>(hash >> 32);
        for (u32 h = static_cast<u32>(hash) & header.nameMask; nameKeys[h] != ~0ull; h = (h + 1) & header.nameMask) {
            if (static_cast<u32>(nameKeys[h] >> 32) != tag) continue;
            u32 i = static_cast<u32>(nameKeys[h]), d = nameOrder[i];
            if (length(d) != m || memcmp(name(d), q, m)) continue;
            if (!f(d)) return;
            for (i++; i < header.docs;) {
                u32 end = std::min(header.docs, i + 16);
                for (u32 k = i; k < end; k++) { d = nameOrder[k]; fetch(start + d); fetch(kind + d); fetch(place + d); }
                for (u32 k = i; k < end; k++) fetch(text + start[nameOrder[k]]);
                for (; i < end; i++) { d = nameOrder[i]; if (length(d) != m || memcmp(name(d), q, m) || !f(d)) return; }
            }
            return;
        }
    }

    // 有没有名字和 q 完全相同的（只比哈希，可能误报，不会漏报）
    bool mayExact(u64 hash) const {
        if (header.docs) for (u32 h = static_cast<u32>(hash) & header.nameMask; nameKeys[h] != ~0ull; h = (h + 1) & header.nameMask) if (static_cast<u32>(nameKeys[h] >> 32) == static_cast<u32>(hash >> 32)) return true;
        return false;
    }

    void build(Docs& in, const std::wstring& path, bool temporary, bool base, bool countsOnly, int threads, Header stamp, const std::atomic<bool>* stop = nullptr);
};

// ---------------- 建索引 ----------------

struct Cancelled : std::exception {};
template<class T> class Buffer {      // 大块临时内存直接向系统要、直接还，不留在堆里
    T* p; size_t n;
public:
    explicit Buffer(size_t count) : p(static_cast<T*>(VirtualAlloc(nullptr, std::max<size_t>(1, count) * sizeof(T), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE))), n(count) { if (!p) throw std::bad_alloc(); }
    ~Buffer() { VirtualFree(p, 0, MEM_RELEASE); }
    Buffer(const Buffer&) = delete; Buffer& operator=(const Buffer&) = delete;
    T* data() { return p; } T& operator[](size_t i) { return p[i]; } size_t size() const { return n; }
};
template<class F> void parallel(int threads, F&& f) {
    std::vector<std::thread> pool; std::exception_ptr error; std::atomic<bool> failed{ false };
    auto run = [&](int i) { try { f(i); } catch (...) { if (!failed.exchange(true)) error = std::current_exception(); } };
    int priority = GetThreadPriority(GetCurrentThread());
    for (int i = 1; i < threads; i++) pool.emplace_back([&, i] { SetThreadPriority(GetCurrentThread(), priority); run(i); });
    run(0); for (auto& t : pool) t.join();
    if (error) std::rethrow_exception(error);
}

struct SuffixItem { u64 key; u32 at; };
inline void sortSuffixes(const char* text, u32* at, u32 n, u32 depth, std::vector<SuffixItem>& scratch) {
    if (n < 2) return;
    size_t base = scratch.size(); scratch.resize(base + n);
    SuffixItem* items = scratch.data() + base;
    for (u32 i = 0; i < n; i++) { if (i + 16 < n) _mm_prefetch(text + at[i + 16] + depth, _MM_HINT_T0); items[i] = { suffixKey(text + at[i] + depth), at[i] }; }
    std::sort(items, items + n, [](const SuffixItem& a, const SuffixItem& b) { return a.key != b.key ? a.key < b.key : a.at < b.at; });
    for (u32 i = 0; i < n; i++) at[i] = items[i].at;
    // 前 8 字节相同、名字还没结束的继续往后比
    std::vector<std::pair<u32, u32>> runs;
    for (u32 i = 0; i < n;) { u32 j = i + 1; while (j < n && items[j].key == items[i].key) j++; if (j - i > 1 && (items[i].key & 255)) runs.push_back({ i, j }); i = j; }
    scratch.resize(base);
    for (auto [i, j] : runs) sortSuffixes(text, at + i, j - i, depth + 8, scratch);
}

// 在很多候选里留下名次最前、互不相同的 ListSize 个
struct Best {
    u32 items[ListSize * 8]; u32 n = 0, limit = None;
    void add(u32 key) { if (key < limit) { items[n++] = key; if (n == ListSize * 8) trim(); } }
    void trim(bool byDoc = true) {
        std::sort(items, items + n);
        u32 k = 0;
        for (u32 i = 0; i < n && k < ListSize; i++) {
            bool seen = false;
            for (u32 j = 0; j < k && !seen; j++) seen = byDoc ? docOf(items[j]) == docOf(items[i]) : items[j] == items[i];
            if (!seen) items[k++] = items[i];
        }
        n = k; if (k == ListSize) limit = items[k - 1];
    }
};

inline void Segment::build(Docs& in, const std::wstring& path, bool temporary, bool base, bool countsOnly, int threads, Header stamp, const std::atomic<bool>* stop) {
    nodeFrom = base ? LargeNode : countsOnly ? GraveNode : LayerNode; ranked = !countsOnly;
    auto check = [&] { if (stop && stop->load(std::memory_order_relaxed)) throw Cancelled(); };
    u32 n = in.count();
    if (n >= MaxDocs || in.text.size() > 0xf0000000u) throw std::length_error("too many files");
    header = stamp; memcpy(header.magic, Magic, 8); header.version = FormatVersion; header.docs = n; header.textBytes = static_cast<u32>(in.text.size()); header.complete = 0;

    // 名次就是编号
    i64 clock = header.built = now();
    std::vector<std::pair<u64, u32>> order(n);
    std::vector<u16> ranks(n);
    for (u32 i = 0; i < n; i++) {
        ranks[i] = staticRank(in.place[i], characters(in.name(i), in.length(i)), in.time[i], clock);
        order[i] = { static_cast<u64>(in.place[i] >> 7) << 63 | static_cast<u64>(ranks[i] & 0x7fff) << 48 | (~static_cast<u64>(std::max<i64>(0, in.time[i])) >> 16), i };
    }
    std::sort(order.begin(), order.end());
    check();

    u32 suffixCount = 0; for (char c : in.text) suffixCount += c && !continuation(c);
    header.suffixes = suffixCount;
    u64 cursor = 4096;
    auto place_ = [&](Section s, u64 bytes) { header.at[s] = cursor; cursor = (cursor + bytes + 63) & ~63ull; };
    place_(Text, in.text.size() + 16); place_(Bits, in.text.size() / 8 + 2); place_(Start, (n + 1ull) * 4); place_(Rank, n * 2ull); place_(Kind, n); place_(Place, n);
    place_(Parent, base ? n * 4ull : 0); place_(ParentId, base ? 0 : n * 8ull); place_(Size, n * 8ull); place_(Time, n * 8ull); place_(Ids, n * 8ull); place_(IdDocs, n * 4ull); place_(IdIndex, n * 4ull);
    place_(Suffixes, suffixCount * 4ull); place_(Entries, suffixCount * 4ull); place_(Pairs, 65537 * 4ull); place_(Samples, (suffixCount / 16 + 1ull) * 8); place_(NameOrder, n * 4ull); place_(RecentOrder, countsOnly ? 0 : n * 4ull);
    storage.create(path, temporary);
    u8* a = storage.extend(cursor);
    auto section = [&](Section s) { return a + header.at[s]; };
    auto wText = reinterpret_cast<char*>(section(Text)); auto wBits = section(Bits); auto wStart = reinterpret_cast<u32*>(section(Start)); auto wRank = reinterpret_cast<u16*>(section(Rank));
    auto wIds = reinterpret_cast<u64*>(section(Ids)); auto wIdDocs = reinterpret_cast<u32*>(section(IdDocs)); auto wIdIndex = reinterpret_cast<u32*>(section(IdIndex));
    u32 at = 0;
    std::vector<std::pair<u64, u32>> byId(n);
    for (u32 d = 0; d < n; d++) {
        u32 i = order[d].second, len = in.length(i);
        memcpy(wText + at, in.name(i), len + 1ull); wStart[d] = at; wRank[d] = ranks[i];
        for (u32 k = 0; k < len; k++) if (testBit(in.bits.data(), in.start[i] + static_cast<size_t>(k))) setBit(wBits, at + static_cast<size_t>(k));
        section(Kind)[d] = in.category[i]; section(Place)[d] = in.place[i];
        reinterpret_cast<i64*>(section(Size))[d] = in.size[i]; reinterpret_cast<i64*>(section(Time))[d] = in.time[i];
        if (!base) reinterpret_cast<u64*>(section(ParentId))[d] = in.parent[i];
        byId[d] = { in.id[i], d }; at += len + 1;
    }
    wStart[n] = at;
    std::sort(byId.begin(), byId.end());
    for (u32 i = 0; i < n; i++) { wIds[i] = byId[i].first; wIdDocs[i] = byId[i].second; wIdIndex[byId[i].second] = i; }
    std::vector<std::pair<u64, u32>>().swap(byId);
    if (base) {
        auto wParent = reinterpret_cast<u32*>(section(Parent));
        parallel(threads, [&](int t) {
            for (u32 d = static_cast<u32>(static_cast<u64>(n) * t / threads), end = static_cast<u32>(static_cast<u64>(n) * (t + 1) / threads); d < end; d++) {
                u64 p = in.parent[order[d].second];
                const u64* f = std::lower_bound(wIds, wIds + n, p);
                wParent[d] = p == header.rootId || f == wIds + n || *f != p ? None : wIdDocs[f - wIds];
            }
        });
    }
    // 输入已经抄进映射，先还掉
    in = Docs(); std::vector<std::pair<u64, u32>>().swap(order); std::vector<u16>().swap(ranks);
    check();

    // 后缀按前两个字节分桶，桶内按 8 字节的键排
    auto wSuffixes = reinterpret_cast<u32*>(section(Suffixes)); auto wEntries = reinterpret_cast<u32*>(section(Entries)); auto wPairs = reinterpret_cast<u32*>(section(Pairs));
    u32 bytes = header.textBytes;
    {
        std::vector<u32> cursorOf(65537);
        for (u32 p = 0; p < bytes; p++) if (wText[p] && !continuation(wText[p])) cursorOf[(static_cast<u8>(wText[p]) << 8 | static_cast<u8>(wText[p + 1])) + 1]++;
        for (u32 i = 1; i <= 65536; i++) cursorOf[i] += cursorOf[i - 1];
        memcpy(wPairs, cursorOf.data(), 65537 * 4);
        for (u32 p = 0; p < bytes; p++) if (wText[p] && !continuation(wText[p])) wSuffixes[cursorOf[static_cast<u8>(wText[p]) << 8 | static_cast<u8>(wText[p + 1])]++] = p;
    }
    check();
    Buffer<u8> common(suffixCount + 1ull);
    std::vector<u32> blockDoc(bytes / 64 + 2);      // 每 64 字节所在的名字，用来从位置找回文件
    for (u32 d = 0, b = 0; b < blockDoc.size(); b++) { while (d + 1 < n && wStart[d + 1] <= b * 64ull) d++; blockDoc[b] = d; }
    auto wKind = section(Kind); auto wPlace = section(Place); auto wSamples = reinterpret_cast<u64*>(section(Samples));
    std::atomic<u32> next{ 0 };
    parallel(threads, [&](int) {
        std::vector<SuffixItem> scratch;
        for (;;) {
            u32 pair = next.fetch_add(1); if (pair >= 65536) break;
            u32 l = wPairs[pair], r = wPairs[pair + 1]; if (l == r) continue;
            check();
            if (pair & 255) sortSuffixes(wText, wSuffixes + l, r - l, 2, scratch);
            common[l] = 0;
            for (u32 i = l; i < r; i++) {
                if (i + 12 < r) { u32 p = wSuffixes[i + 12]; _mm_prefetch(wText + p, _MM_HINT_T0); _mm_prefetch(reinterpret_cast<const char*>(&blockDoc[p / 64]), _MM_HINT_T0); }
                if (i + 6 < r) { u32 d = blockDoc[wSuffixes[i + 6] / 64]; _mm_prefetch(reinterpret_cast<const char*>(&wStart[d]), _MM_HINT_T0); _mm_prefetch(reinterpret_cast<const char*>(&wKind[d]), _MM_HINT_T0); }
                u32 p = wSuffixes[i], d = blockDoc[p / 64];
                while (d + 1 < n && wStart[d + 1] <= p) d++;
                bool clutter = wPlace[d] >> 7;
                u32 band = p == wStart[d] ? (clutter ? PrefixClutter : Prefix) : wordStart(wText, wBits, wStart[d], p) ? (clutter ? WordClutter : Word) : clutter ? MiddleClutter : Middle;
                wEntries[i] = entry(band, d, wKind[d]);
                if (i > l) common[i] = static_cast<u8>(std::min(255u, pair & 255 ? commonPrefix(wText + wSuffixes[i - 1], wText + p, 2) : 1u));
                if (i % 16 == 0) wSamples[i / 16] = suffixKey(wText + p);
            }
        }
    });
    for (u32 c = 0; c < 256; c++) for (u32 k = wPairs[c << 8], end = wPairs[(c + 1) << 8], p = 0; p < 256; p++) { u32 l = wPairs[c << 8 | p]; if (l > k && l < end && wPairs[(c << 8 | p) + 1] > l) common[l] = 1; }
    common[suffixCount] = 0;
    check();

    // 按最近修改排的名次
    std::vector<u32> recentRank(n), recentDoc(n);
    if (!countsOnly) {
        auto wTime = reinterpret_cast<const i64*>(section(Time));
        for (u32 i = 0; i < n; i++) recentDoc[i] = i;
        std::sort(recentDoc.begin(), recentDoc.end(), [&](u32 x, u32 y) { return wTime[x] != wTime[y] ? wTime[x] > wTime[y] : x < y; });
        for (u32 i = 0; i < n; i++) recentRank[recentDoc[i]] = i;
        memcpy(section(RecentOrder), recentDoc.data(), n * 4ull);
    }

    // 自底向上走一遍后缀树（用相邻后缀的公共前缀长度还原）：
    // 结点里不同文件的数量 = 后缀数 - 同一文件相邻两次出现的最近公共祖先落在这里的次数。
    struct Open { u32 l; u32 depth; i64 pad; int counts[Categories]; };
    std::vector<Open> open; open.push_back({});
    std::vector<Node> outNodes; std::vector<u32> outLists; std::vector<Wide> outWides; std::vector<ShortKey> keys;
    std::vector<u32> finished, finishedWide;       // 已经算好、还没被上层结点收走的
    std::vector<u32> last(n, None);
    auto best = std::make_unique<Best>(); auto recent = std::make_unique<Best>();
    std::vector<Best> wide(countsOnly ? 0 : Categories * 2);
    auto wNameOrder = reinterpret_cast<u32*>(section(NameOrder)); u32 names = 0;
    auto finish = [&](const Open& o, u32 r, u32 above) {
        Node node{}; node.l = o.l; node.r = r; node.depth = static_cast<u16>(o.depth); for (u32 c = 0; c < Categories; c++) node.counts[c] = static_cast<u32>(o.counts[c]);
        u32 index = static_cast<u32>(outNodes.size());
        if (!countsOnly) {
            best->n = recent->n = 0; best->limit = recent->limit = None;
            auto raw = [&](u32 x, u32 y) { for (u32 i = x; i < y; i++) { best->add(wEntries[i]); u32 k = recentRank[docOf(wEntries[i])]; if (k < recent->limit) { recent->items[recent->n++] = k; if (recent->n == ListSize * 8) recent->trim(false); } } };
            size_t from = finished.size(); while (from && outNodes[finished[from - 1]].l >= o.l) from--;
            u32 x = o.l;
            for (size_t i = from; i < finished.size(); i++) {
                const Node& c = outNodes[finished[i]]; raw(x, c.l); x = c.r;
                for (u32 k = 0; k < c.relevant; k++) best->add(outLists[c.lists + k]);
                for (u32 k = 0; k < c.recent; k++) { u32 v = recentRank[docOf(outLists[c.lists + c.relevant + k])]; if (v < recent->limit) { recent->items[recent->n++] = v; if (recent->n == ListSize * 8) recent->trim(false); } }
            }
            raw(x, r); best->trim(); recent->trim(false);
            finished.resize(from); finished.push_back(index);
            node.lists = static_cast<u32>(outLists.size()); node.relevant = static_cast<u8>(best->n); node.recent = static_cast<u8>(recent->n);
            outLists.insert(outLists.end(), best->items, best->items + best->n);
            for (u32 i = 0; i < recent->n; i++) { u32 d = recentDoc[recent->items[i]]; outLists.push_back(entry(0, d, wKind[d])); }
            if (r - o.l >= WideNode) {
                for (auto& w : wide) { w.n = 0; w.limit = None; }
                auto feed = [&](u32 e) { u32 c = categoryOf(e); if (!c) return; wide[c].add(e); };
                auto feedRecent = [&](u32 d, u32 c) { if (!c) return; auto& w = wide[Categories + c]; u32 k = recentRank[d]; if (k < w.limit) { w.items[w.n++] = k; if (w.n == ListSize * 8) w.trim(false); } };
                size_t begin = finishedWide.size(); while (begin && outNodes[finishedWide[begin - 1]].l >= o.l) begin--;
                x = o.l;
                auto rawWide = [&](u32 p, u32 q) { for (u32 i = p; i < q; i++) { u32 e = wEntries[i]; feed(e); feedRecent(docOf(e), categoryOf(e)); } };
                for (size_t i = begin; i < finishedWide.size(); i++) {
                    const Node& c = outNodes[finishedWide[i]]; rawWide(x, c.l); x = c.r;
                    const Wide& w = outWides[c.wide - 1];
                    for (u32 k = 0; k < Categories * 2; k++) for (u32 j = 0; j < w.sizes[k]; j++) { u32 e = outLists[w.lists[k] + j]; if (k < Categories) feed(e); else feedRecent(docOf(e), categoryOf(e)); }
                }
                rawWide(x, r);
                Wide w{};
                for (u32 k = 0; k < Categories * 2; k++) {
                    wide[k].trim(k < Categories); w.lists[k] = static_cast<u32>(outLists.size()); w.sizes[k] = static_cast<u8>(wide[k].n);
                    for (u32 j = 0; j < wide[k].n; j++) { u32 v = wide[k].items[j]; outLists.push_back(k < Categories ? v : entry(0, recentDoc[v], wKind[recentDoc[v]])); }
                }
                outWides.push_back(w); node.wide = static_cast<u32>(outWides.size());
                finishedWide.resize(begin); finishedWide.push_back(index);
            }
        }
        outNodes.push_back(node);
        // 8 字节以内的子串直接登记到表里；这个结点对应长度 (above, depth] 的子串
        const char* s = wText + wSuffixes[o.l];
        for (u32 len = above + 1; len <= std::min(o.depth, 8u); len++) { char head[8]{}; memcpy(head, s, len); keys.push_back({ _byteswap_uint64(load(head)), index, 0 }); }
    };
    for (u32 i = 1; i <= suffixCount; i++) {
        if (!(i & 0xfffff)) check();
        u32 j = i - 1, e = wEntries[j], d = docOf(e), c = categoryOf(e), depth = i < suffixCount ? common[i] : 0;
        if (wSuffixes[j] == wStart[d]) wNameOrder[names++] = d;
        if (last[d] != None) {
            u32 p = last[d]; size_t x = 0, y = open.size();
            while (y - x > 1) { size_t mid = (x + y) / 2; if (open[mid].l <= p) x = mid; else y = mid; }
            open[x].counts[c]--;
        }
        last[d] = j;
        u32 l = j; Open carry{}; carry.counts[c] = 1;
        while (open.back().depth > depth) {
            Open o = open.back(); open.pop_back();
            for (u32 k = 0; k < Categories; k++) o.counts[k] += carry.counts[k];
            if (i - o.l >= nodeFrom) finish(o, i, std::max(depth, open.back().depth));
            l = o.l; carry = o;
        }
        if (open.back().depth < depth) { Open o{}; o.l = l; o.depth = depth; open.push_back(o); }
        for (u32 k = 0; k < Categories; k++) open.back().counts[k] += carry.counts[k];
    }
    check();

    // 第二部分：结点、名次表、三张散列表
    auto mask = [](size_t items) { u32 m = 15; while (m < items * 2) m = m * 2 + 1; return m; };
    header.nodes = static_cast<u32>(outNodes.size()); header.lists = static_cast<u32>(outLists.size()); header.wides = static_cast<u32>(outWides.size());
    header.shortMask = mask(keys.size()); header.rangeMask = mask(outNodes.size());
    std::vector<u32> groups;
    for (u32 i = 0; i < names; i++) if (!i || wStart[wNameOrder[i] + 1] - wStart[wNameOrder[i]] != wStart[wNameOrder[i - 1] + 1] - wStart[wNameOrder[i - 1]] ||
        memcmp(wText + wStart[wNameOrder[i]], wText + wStart[wNameOrder[i - 1]], wStart[wNameOrder[i] + 1] - wStart[wNameOrder[i]])) groups.push_back(i);
    header.names = static_cast<u32>(groups.size()); header.nameMask = mask(groups.size());
    bool backed = !path.empty();
    u64 viewAt = backed ? (cursor + 65535) & ~65535ull : 0;
    cursor = viewAt;
    place_(Nodes, outNodes.size() * sizeof(Node)); place_(Lists, outLists.size() * 4); place_(Wides, outWides.size() * sizeof(Wide));
    place_(ShortKeys, (header.shortMask + 1ull) * sizeof(ShortKey)); place_(RangeKeys, (header.rangeMask + 1ull) * 4); place_(NameKeys, (header.nameMask + 1ull) * 8);
    u8* b = storage.extend(cursor - viewAt);
    auto second = [&](Section s) { return b + (header.at[s] - viewAt); };
    memcpy(second(Nodes), outNodes.data(), outNodes.size() * sizeof(Node)); memcpy(second(Lists), outLists.data(), outLists.size() * 4); memcpy(second(Wides), outWides.data(), outWides.size() * sizeof(Wide));
    auto wShort = reinterpret_cast<ShortKey*>(second(ShortKeys)); for (u64 i = 0; i <= header.shortMask; i++) wShort[i].node = None;
    for (auto& k : keys) { u32 h = static_cast<u32>(mix(k.text)) & header.shortMask; while (wShort[h].node != None) h = (h + 1) & header.shortMask; wShort[h] = k; }
    auto wRange = reinterpret_cast<u32*>(second(RangeKeys)); memset(wRange, 255, (header.rangeMask + 1ull) * 4);
    for (u32 i = 0; i < outNodes.size(); i++) { u32 h = static_cast<u32>(mix(static_cast<u64>(outNodes[i].l) << 32 | outNodes[i].r)) & header.rangeMask; while (wRange[h] != None) h = (h + 1) & header.rangeMask; wRange[h] = i; }
    auto wNames = reinterpret_cast<u64*>(second(NameKeys)); memset(wNames, 255, (header.nameMask + 1ull) * 8);
    for (u32 i : groups) { u32 d = wNameOrder[i]; u64 hash = hashName(wText + wStart[d], wStart[d + 1] - wStart[d] - 1); u32 h = static_cast<u32>(hash) & header.nameMask; while (wNames[h] != ~0ull) h = (h + 1) & header.nameMask; wNames[h] = (hash >> 32) << 32 | i; }
    header.fileBytes = storage.bytes();
    dead.assign(n / 64 + 1, 0); deadCount = 0;
    if (backed) {
        header.complete = 1; memcpy(a, &header, sizeof header);
        const u8* whole = storage.reopen();
        if (!whole) throw std::runtime_error("index reopen");
        bias = 0; attach(whole, whole);
    } else { bias = viewAt; attach(a, b); }
    makeSteps();
}
}
