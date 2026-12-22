// 内嵌的文件名索引：不需要 Everything，也不需要管理员权限。
//
// 每个 NTFS 固定磁盘一个 Volume：
// - 第一次用普通权限并行列目录建索引，写到数据目录；以后启动直接映射文件，立即可搜。
// - 之后读 USN 日志跟进改动。普通权限读到的记录不带文件名，只有文件编号，按编号打开文件取名字、大小和时间。
// - 索引分层：base（全盘，不可变）+ big / small（近期改动，不可变）+ fresh（最多 FreshLimit 条，直接扫）。
//   改动 = 旧版本标记删除 + 新版本进 fresh；fresh 满了并进 small，small 满了并进 big，big 太大时重建 base。
//   被删掉的名字另外建同样结构的 graves，只用来从总数里减去。
// 只有维护线程改这些结构；查询持共享锁。
#include "FileIndexSegment.h"
#include <winioctl.h>
#include <winternl.h>
#include <condition_variable>
#include <functional>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#pragma comment(lib, "ntdll.lib")
#undef small      // rpcndr.h 把它定义成 char
#define API extern "C" __declspec(dllexport)

extern "C" NTSTATUS NTAPI NtQueryDirectoryFile(HANDLE, HANDLE, PVOID, PVOID, PIO_STATUS_BLOCK, PVOID, ULONG, ULONG, BOOLEAN, PUNICODE_STRING, BOOLEAN);
extern "C" NTSTATUS NTAPI NtQueryInformationFile(HANDLE, PIO_STATUS_BLOCK, PVOID, ULONG, FILE_INFORMATION_CLASS);

namespace fileindex {
constexpr u32 FreshLimit = 256, SmallLimit = 16384;
constexpr u32 IdleFreshLimit = 4096;      // 没人搜索时攒多一些再合并；打开搜索窗口时马上补齐
constexpr u32 IdleMerge = 8192;           // 长时间没人搜索时，攒到这么多就整体合并
constexpr u32 PatchSize = 128;
inline ULONGLONG retryUnit = 60000;       // 失败后重试的间隔单位（毫秒），测试里改短
inline ULONGLONG quietTime = 600000; inline i64 mergeGap = 72000000000;      // 多久没人搜索算空闲（毫秒）；两次空闲合并至少隔多久（100 纳秒）。测试里改短
constexpr u32 AnyFile = 100;      // 分类参数：除文件夹以外的全部
constexpr DWORD ReadJournalUnprivileged = CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 234, METHOD_NEITHER, FILE_ANY_ACCESS);

struct Handle {
    HANDLE h = INVALID_HANDLE_VALUE;
    Handle() = default; explicit Handle(HANDLE v) : h(v) {} ~Handle() { if (h != INVALID_HANDLE_VALUE && h) CloseHandle(h); }
    Handle(const Handle&) = delete; Handle& operator=(const Handle&) = delete;
    explicit operator bool() const { return h != INVALID_HANDLE_VALUE && h; }
};
struct Exclusive { SRWLOCK& l; explicit Exclusive(SRWLOCK& x) : l(x) { AcquireSRWLockExclusive(&l); } ~Exclusive() { ReleaseSRWLockExclusive(&l); } };

// 测试程序定义 FILEINDEX_TRACE 后打印各阶段的耗时
#ifdef FILEINDEX_TRACE
struct Phase { const char* name; ULONGLONG at = GetTickCount64(); explicit Phase(const char* n) : name(n) {} ~Phase() { if (GetTickCount64() - at > 200) printf("    [%s %llu ms]\n", name, GetTickCount64() - at); } };
#else
struct Phase { explicit Phase(const char*) {} ~Phase() {} };
#endif

// ---------------- 分类与杂项目录 ----------------

struct Kinds {
    std::unordered_map<std::string, u8> map; u64 hash = 0;
    // "doc docx|xls xlsx|..."：从 Document（2）开始依次是各分类的扩展名，清单在 FileSearch.Extensions
    void parse(const wchar_t* s) {
        map.clear(); std::string all; fold(s, wcslen(s), all); hash = hashName(all.data(), static_cast<u32>(all.size()));
        u8 kind = 2; std::string word;
        for (size_t i = 0; i <= all.size(); i++) {
            char c = i < all.size() ? all[i] : '|';
            if (c != ' ' && c != '|') { word += c; continue; }
            if (!word.empty()) map.emplace(std::move(word), kind);
            word.clear(); if (c == '|') kind++;
        }
    }
    u32 of(const wchar_t* s, size_t n) const {
        size_t dot = n; while (dot && s[dot - 1] != L'.') dot--;
        if (!dot || n - dot > 12) return 0;
        std::string ext; fold(s + dot, n - dot, ext);
        auto f = map.find(ext); return f == map.end() ? 0 : f->second;
    }
};
bool clutterName(const char* s, size_t n) {
    if (!n) return false;
    if (s[0] == '.' || s[0] == '$') return true;
    static const std::unordered_set<std::string> names{ "appdata", "temp", "tmp", "node_modules", "__pycache__", "site-packages", "winsxs", "system volume information" };
    return n >= 3 && n <= 25 && names.count(std::string(s, n));
}
u8 placeUnder(u8 parentPlace, const char* parentName, size_t n) {
    u32 depth = std::min(127, (parentPlace & 127) + 1);
    return static_cast<u8>(depth | ((parentPlace & 128) || clutterName(parentName, n) ? 128 : 0));
}

// ---------------- 直接扫描（fresh，以及第一次建索引时已经找到的部分） ----------------

// 在 text 里找 q 的每次出现；q 不含 0，所以不会跨名字。f 返回下一次从哪里接着找。
template<class F> void scanText(const char* text, size_t n, const char* q, size_t m, F&& f) {
    if (!m || n < m) return;
    size_t i = 0, end = n - m + 1;
    __m128i first = _mm_set1_epi8(q[0]), final = _mm_set1_epi8(q[m - 1]);
    while (i < end) {
        if (n - i >= m + 15) {
            __m128i a = _mm_cmpeq_epi8(first, _mm_loadu_si128(reinterpret_cast<const __m128i*>(text + i)));
            __m128i b = _mm_cmpeq_epi8(final, _mm_loadu_si128(reinterpret_cast<const __m128i*>(text + i + m - 1)));
            u32 mask = static_cast<u32>(_mm_movemask_epi8(_mm_and_si128(a, b)));
            size_t next = i + 16;
            while (mask) {
                unsigned long bit; _BitScanForward(&bit, mask); mask &= mask - 1;
                size_t at = i + bit;
                if (m <= 2 || !memcmp(text + at + 1, q + 1, m - 2)) { size_t go = f(at); if (go >= next) { next = go; break; } if (go > at + 1) mask &= ~0u << std::min<size_t>(31, go - i); }
            }
            i = next;
        } else { if (text[i] == q[0] && !memcmp(text + i, q, m)) i = std::max(i + 1, f(i)); else i++; }
    }
}
bool contains(const char* s, u32 n, const char* q, size_t m) {
    if (m > n) return false;
    for (const char* p = s, *end = s + n - m + 1; p < end; p++) { p = static_cast<const char*>(memchr(p, q[0], end - p)); if (!p) return false; if (!memcmp(p, q, m)) return true; }
    return false;
}
// FileRanking.Match 的档：4 完全相同、3 开头、2 词首、1 中间、0 没有
int tierOf(const char* text, const u8* bits, size_t start, u32 n, const std::string& q) {
    if (q.empty() || q.size() > n) return 0;
    int tier = 0;
    for (u32 i = 0; i + q.size() <= n; i++) {
        const char* p = static_cast<const char*>(memchr(text + start + i, q[0], n - q.size() - i + 1));
        if (!p) break;
        i = static_cast<u32>(p - text - start);
        if (memcmp(p, q.data(), q.size())) continue;
        if (!i) return n == q.size() ? 4 : 3;
        if (wordStart(text, bits, start, start + i)) return 2;
        tier = 1;
    }
    return tier;
}
u32 bandFor(int tier, bool clutter) {
    switch (tier) { case 4: return clutter ? ExactClutter : Exact; case 3: return clutter ? PrefixClutter : Prefix; case 2: return clutter ? WordClutter : Word; default: return clutter ? MiddleClutter : Middle; }
}

// ---------------- 查询 ----------------

enum class TermKind { Text, Wildcard, Path };
struct Term { TermKind kind; bool negate; std::string text, literal; };
struct Query {
    std::vector<Term> terms; std::vector<std::string> extensions; bool byExtension = false;
    std::string whole;                // 去掉首尾空白的整句，用来判断整句命中
    u32 category = 0; bool recent = false; u32 need = 0; HANDLE cancel = nullptr;
    bool simple() const { return terms.size() == 1 && terms[0].kind == TermKind::Text && !terms[0].negate && !byExtension; }
    const std::string& literal(const Term& t) const { return t.kind == TermKind::Text ? t.text : t.literal; }
    bool accepts(u32 kind) const { return !category || (category == AnyFile ? kind != FolderCategory : kind == category); }
    bool cancelled() const { return cancel && WaitForSingleObject(cancel, 0) == WAIT_OBJECT_0; }
};
struct QueryCancelled : std::exception {};

// 最常见的输入：一个词，没有任何语法。复用 q 里已有的缓冲区，不分配内存。
bool parsePlain(const wchar_t* s, Query& q) {
    while (*s == L' ' || *s == L'\t' || *s == 0x3000) s++;
    size_t n = wcslen(s); while (n && (s[n - 1] == L' ' || s[n - 1] == L'\t' || s[n - 1] == 0x3000)) n--;
    if (!n || n > 260) return false;
    for (size_t i = 0; i < n; i++) switch (s[i]) { case L' ': case L'\t': case 0x3000: case L'"': case L'!': case L'*': case L'?': case L'\\': case L'/': case L':': return false; }
    q.terms.resize(1); Term& t = q.terms[0]; t.kind = TermKind::Text; t.negate = false; t.text.clear(); fold(s, n, t.text);
    q.extensions.clear(); q.byExtension = false; q.category = 0; return true;
}
Query parse(const wchar_t* s, const wchar_t* extensions) {
    Query q; size_t n = wcslen(s);
    auto space = [](wchar_t c) { return c == L' ' || c == L'\t' || c == 0x3000; };
    auto list = [&](const std::string& all) { q.byExtension = true; std::string word; for (size_t i = 0; i <= all.size(); i++) { char c = i < all.size() ? all[i] : ';'; if (c == ';' || c == ',' || c == ' ') { if (!word.empty()) q.extensions.push_back("." + word); word.clear(); } else word += c; } };
    if (extensions) { std::string all; fold(extensions, wcslen(extensions), all); list(all); }
    { size_t a = 0, b = n; while (a < b && space(s[a])) a++; while (b > a && space(s[b - 1])) b--; fold(s + a, b - a, q.whole); }
    for (size_t i = 0; i < n;) {
        if (space(s[i])) { i++; continue; }
        bool negate = false, quoted = false; std::wstring word;
        if (s[i] == L'!' && i + 1 < n && !space(s[i + 1])) { negate = true; i++; }
        for (; i < n && !space(s[i]); i++) {
            if (s[i] != L'"') { word += s[i]; continue; }
            quoted = true; for (i++; i < n && s[i] != L'"'; i++) word += s[i];
            if (i >= n) break;
        }
        if (word.empty()) continue;
        for (auto& c : word) if (c == L'/') c = L'\\';
        std::string text; fold(word.data(), word.size(), text);
        if (!quoted && !negate) {
            if (text == "folder:") { q.category = FolderCategory; continue; }
            if (text == "file:") { if (!q.category) q.category = AnyFile; continue; }
            if (text.rfind("ext:", 0) == 0) { list(text.substr(4)); continue; }
        }
        Term t{ TermKind::Text, negate, text, text };
        if (text.find('\\') != std::string::npos) t.kind = TermKind::Path;
        else if (!quoted && text.find_first_of("*?") != std::string::npos) {
            t.kind = TermKind::Wildcard; t.literal.clear(); std::string part;
            for (size_t k = 0; k <= text.size(); k++) { char c = k < text.size() ? text[k] : '*'; if (c == '*' || c == '?') { if (part.size() > t.literal.size()) t.literal = part; part.clear(); } else part += c; }
        }
        q.terms.push_back(std::move(t));
    }
    return q;
}
bool wildcard(const char* p, const char* pe, const char* s, const char* se) {
    const char* star = nullptr; const char* back = nullptr;
    auto step = [&](const char* x) { do x++; while (x < se && continuation(*x)); return x; };
    while (s < se) {
        if (p < pe && *p == '*') { star = ++p; back = s; }
        else if (p < pe && *p == '?') { p++; s = step(s); }
        else if (p < pe && *p == *s) { p++; s++; }
        else if (star) { p = star; back = step(back); s = back; }
        else return false;
    }
    while (p < pe && *p == '*') p++;
    return p == pe;
}

struct Hit { u64 key; u32 doc; u16 part, volume; bool operator<(const Hit& o) const { return key != o.key ? key < o.key : part != o.part ? part < o.part : doc < o.doc; } };
u64 relevanceKey(u32 band, u16 rank, u32 doc) { return static_cast<u64>(band) << 48 | static_cast<u64>(rank) << 32 | doc; }
u64 recentKey(i64 time) { return ~static_cast<u64>(std::max<i64>(0, time)); }

// 已经排好序的短列表：查询快路径不碰堆
// raw：键里还没有填名次（或时间）。base 里的先后就是编号的先后，只有要和别的层合并时才去读，省掉几十次内存访问
struct Hits { u32 n = 0; bool raw = false; Hit items[ListSize * 2]; };

// 找出一小段里互不相同的文件，每个留最好的档
struct Distinct {
    u32 stamp[1024]{}, slot[1024]{}, epoch = 0; u32 items[LargeNode]; u32 n = 0;
    void reset() { if (!++epoch) { memset(stamp, 0, sizeof stamp); epoch = 1; } n = 0; }
    bool add(u32 e) {
        u32 d = docOf(e);
        for (u32 h = (d * 0x9e3779b1u) >> 22;; h = (h + 1) & 1023) {
            if (stamp[h] != epoch) { stamp[h] = epoch; slot[h] = n; items[n++] = e; return true; }
            if (docOf(items[slot[h]]) == d) { if (e < items[slot[h]]) items[slot[h]] = e; return false; }
        }
    }
};
thread_local Distinct distinct;

struct Pile {      // 两层不可变段加一小批直接扫的
    std::shared_ptr<Segment> big, small; Docs fresh; std::vector<u8> gone; u32 goneCount = 0;
    void clear() { big.reset(); small.reset(); fresh = Docs(); gone.clear(); goneCount = 0; }
};

// 结点的计数是建索引时算的，包含后来删除的，由 graves 减去。没有结点的小段，以及名单已经列全的结点，逐条数还在的
bool exactCounts(const Segment& s, const Range& g) { return !g.node || (s.ranked && g.node->relevant < ListSize); }
void addCounts(const Segment& s, const Range& g, u32* counts, u32 sign) {
    if (g.node && exactCounts(s, g)) { const u32* list = s.lists + g.node->lists; for (u32 i = 0; i < g.node->relevant; i++) counts[categoryOf(list[i])] += s.isDead(docOf(list[i])) ? 0 : sign; return; }
    if (g.node) { for (u32 c = 0; c < Categories; c++) counts[c] += sign * g.node->counts[c]; return; }
    distinct.reset(); for (u32 i = g.l; i < g.r; i++) if (distinct.add(s.entries[i])) counts[categoryOf(s.entries[i])] += s.isDead(docOf(s.entries[i])) ? 0 : sign;
}
void subtractPile(const Pile& p, const std::string& q, u32* counts) {
    u32 m = static_cast<u32>(q.size());
    if (p.big) addCounts(*p.big, p.big->find(q.data(), m), counts, 0u - 1);
    if (p.small) addCounts(*p.small, p.small->find(q.data(), m), counts, 0u - 1);
    const Docs& f = p.fresh; u32 d = 0;
    if (f.may(q.data(), m)) scanText(f.text.data(), f.text.size(), q.data(), m, [&](size_t at) { while (d + 1 < f.count() && f.start[d + 1] <= at) d++; counts[f.category[d]]--; return static_cast<size_t>(f.start[d]) + f.length(d) + 1; });
}

// 名字里有 text 的文件里最近改过的若干个。命中多时沿着全盘的时间次序走，很快就凑够；命中少时读那一段。
void recentOf(const Segment& s, u32 l, u32 r, const char* text, u32 m, u32 category, u32 matches, u32 want, std::vector<std::pair<u64, u32>>& out) {
    out.clear(); auto fits = [&](u32 c) { return !category || (category == AnyFile ? c != FolderCategory : c == category); };
    if (static_cast<u64>(want) * s.count() / std::max(1u, matches) < (r - l) / 4) {
        for (u32 i = 0; i < s.count() && out.size() < want; i++) {
            u32 d = s.recentOrder[i]; if (i + 8 < s.count()) { _mm_prefetch(reinterpret_cast<const char*>(&s.start[s.recentOrder[i + 8]]), _MM_HINT_T0); }
            if (fits(s.kind[d]) && !s.isDead(d) && contains(s.name(d), s.length(d), text, m)) out.push_back({ recentKey(s.time[d]), entry(0, d, s.kind[d]) });
        }
        return;
    }
    u64 limit = ~0ull;
    auto trim = [&] { std::sort(out.begin(), out.end()); out.erase(std::unique(out.begin(), out.end()), out.end()); if (out.size() >= want) { out.resize(want); limit = out.back().first; } };
    for (u32 i = l; i < r; i++) {
        u32 e = s.entries[i], d = docOf(e); if (!fits(categoryOf(e)) || s.isDead(d)) continue;
        u64 k = recentKey(s.time[d]); if (k <= limit) { out.push_back({ k, e & 0x1fffffff }); if (out.size() >= std::max(512u, want * 8)) trim(); }
    }
    trim();
}
std::atomic<u32> missed{ 0 };      // 预先算好的名单不够用、只好整段重读的次数
// 一段里的前若干名；预先算好的不够用时返回 false（翻到后面的页、很多已删除的），由 collect 重新算。
bool topOf(const Segment& s, u32 part, const Range& g, const Query& q, const std::string& text, u32* counts, Hits& out) {
    out.n = 0; out.raw = true; u32 m = static_cast<u32>(text.size());
    auto push = [&](u32 e) { u32 d = docOf(e); out.items[out.n++] = { static_cast<u64>(bandOf(e)) << 48 | d, d, static_cast<u16>(part), 0 }; };
    if (!g.node) {
        distinct.reset(); for (u32 i = g.l; i < g.r; i++) distinct.add(s.entries[i]);
        u32* items = distinct.items; u32 n = 0;
        for (u32 i = 0; i < distinct.n; i++) { u32 e = items[i]; if (s.isDead(docOf(e))) continue; counts[categoryOf(e)]++; if (q.accepts(categoryOf(e))) items[n++] = e; }
        if (q.recent) {
            if (n > ListSize) { std::nth_element(items, items + ListSize, items + n, [&](u32 a, u32 b) { return s.time[docOf(a)] > s.time[docOf(b)]; }); if (q.need > ListSize) return false; n = ListSize; }
        } else {
            if (s.mayExact(hashName(text.data(), m))) for (u32 i = 0; i < n; i++) if ((bandOf(items[i]) == Prefix || bandOf(items[i]) == PrefixClutter) && s.length(docOf(items[i])) == m) items[i] = toExact(items[i]);
            if (n > ListSize) { std::nth_element(items, items + ListSize, items + n); if (q.need > ListSize) return false; n = ListSize; }
            std::sort(items, items + n);
        }
        for (u32 i = 0; i < n; i++) push(items[i]);
        if (q.recent) { for (u32 i = 0; i < out.n; i++) out.items[i].key = recentKey(s.time[out.items[i].doc]); std::sort(out.items, out.items + out.n); out.raw = false; }
        return true;
    }
    const Node& node = *g.node;
    if (!q.category) for (u32 i = 0; i < ListSize; i += 16) _mm_prefetch(reinterpret_cast<const char*>(s.lists + node.lists + (q.recent ? node.relevant : 0) + i), _MM_HINT_T0);
    addCounts(s, g, counts, 1);
    if (q.need > ListSize) return false;
    const u32* list; u32 n, total = 0;
    for (u32 c = 0; c < Categories; c++) if (q.accepts(c)) total += node.counts[c];
    if (q.category && q.category < Categories && node.wide) { const Wide& w = s.wides[node.wide - 1]; u32 k = q.category + (q.recent ? Categories : 0); list = s.lists + w.lists[k]; n = w.sizes[k]; }
    else { list = s.lists + node.lists + (q.recent ? node.relevant : 0); n = q.recent ? node.recent : node.relevant; }
    // 列表只有前 ListSize 名：按分类筛掉或已删除的多了就不够，改成顺序读这一整段
    static thread_local Best scanned; static thread_local std::vector<std::pair<u64, u32>> scannedRecent; static thread_local u32 recentItems[ListSize];
    if (n == ListSize) {
        u32 usable = 0; for (u32 i = 0; i < n; i++) usable += q.accepts(categoryOf(list[i])) && !s.isDead(docOf(list[i]));
        if (usable < std::min(q.need, total)) {
            u32 key = static_cast<u32>(g.node - s.nodes) * 32 + (q.recent ? 16 : 0) + (q.category < Categories ? q.category : 0);
            if (auto patch = s.patches.find(key); patch != s.patches.end()) { list = patch->second.data(); n = static_cast<u32>(patch->second.size()); usable = 0; for (u32 i = 0; i < n; i++) usable += q.accepts(categoryOf(list[i])) && !s.isDead(docOf(list[i])); if (n < PatchSize) usable = None; }
        }
        if (usable < std::min(q.need, total)) {
            if (!q.category) missed.fetch_add(1, std::memory_order_relaxed);
            if (q.recent) {
                recentOf(s, g.l, g.r, text.data(), m, q.category, total, ListSize, scannedRecent);
                n = static_cast<u32>(scannedRecent.size()); for (u32 i = 0; i < n; i++) recentItems[i] = scannedRecent[i].second; list = recentItems;
            } else {
                scanned.n = 0; scanned.limit = None;
                for (u32 i = g.l; i < g.r; i++) { u32 e = s.entries[i]; if (e < scanned.limit && q.accepts(categoryOf(e)) && !s.isDead(docOf(e))) scanned.add(e); }
                scanned.trim(); n = scanned.n; list = scanned.items;
            }
        }
    }
    u32 exacts = 0;
    if (!q.recent) {      // 名字完全相同的排最前；它们在列表里还是「开头命中」
        // nameOrder 里同名的按编号排，杂项目录里的本来就在后面
        s.exact(text.data(), m, [&](u32 d) { if (!s.isDead(d) && q.accepts(s.kind[d])) push(entry(s.place[d] >> 7 ? ExactClutter : Exact, d, s.kind[d])); return out.n < ListSize; });
        exacts = out.n;
    }
    u32 kept = 0;
    if (exacts) for (u32 i = 0; i < n; i++) _mm_prefetch(reinterpret_cast<const char*>(s.start + docOf(list[i])), _MM_HINT_T0);
    for (u32 i = 0; i < n && kept < q.need; i++) {
        u32 e = list[i], d = docOf(e);
        if (!q.accepts(categoryOf(e)) || s.isDead(d)) continue;
        if (exacts && (bandOf(e) == Prefix || bandOf(e) == PrefixClutter) && s.length(d) == m) continue;
        push(e); kept++;
    }
    if (exacts) std::sort(out.items, out.items + out.n);
    return true;
}
void keep(std::vector<Hit>& hits, size_t need) {
    if (hits.size() > need) { std::nth_element(hits.begin(), hits.begin() + need, hits.end()); hits.resize(need); }
    std::sort(hits.begin(), hits.end());
}
void collect(const Segment& s, u32 part, const Range& g, const Query& q, const std::string& text, std::vector<Hit>& out) {
    std::vector<u8> best(s.count(), 255);
    for (u32 i = g.l; i < g.r; i++) { u32 e = s.entries[i], d = docOf(e); if (bandOf(e) < best[d]) best[d] = static_cast<u8>(bandOf(e)); if (!(i & 0xfffff) && q.cancelled()) throw QueryCancelled(); }
    s.exact(text.data(), static_cast<u32>(text.size()), [&](u32 d) { best[d] = static_cast<u8>(s.place[d] >> 7 ? ExactClutter : Exact); return true; });
    std::vector<Hit> hits;
    for (u32 d = 0; d < s.count(); d++) if (best[d] != 255 && !s.isDead(d) && q.accepts(s.kind[d])) hits.push_back({ q.recent ? recentKey(s.time[d]) : relevanceKey(best[d], s.rank[d], d), d, static_cast<u16>(part), 0 });
    keep(hits, q.need); out.insert(out.end(), hits.begin(), hits.end());
}

// ---------------- 列目录 ----------------

struct DirectoryEntry { ULONG next, index; LARGE_INTEGER created, accessed, written, changed, end, allocated; ULONG attributes, nameLength, tag; CCHAR shortLength; WCHAR shortName[12]; LARGE_INTEGER id; WCHAR name[1]; };
constexpr ULONG FileIdBothDirectoryInformation = 37;

// 返回 false 表示打不开（没有权限或已经不在）
template<class F> bool listDirectory(const std::wstring& path, std::vector<char>& buffer, F&& f) {
    Handle h(CreateFileW(path.c_str(), FILE_LIST_DIRECTORY | SYNCHRONIZE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
    if (!h) return false;
    IO_STATUS_BLOCK io{};
    while (NtQueryDirectoryFile(h.h, nullptr, nullptr, nullptr, &io, buffer.data(), static_cast<ULONG>(buffer.size()), FileIdBothDirectoryInformation, FALSE, nullptr, FALSE) >= 0) {
        for (char* p = buffer.data();;) {
            auto& e = *reinterpret_cast<DirectoryEntry*>(p); size_t n = e.nameLength / 2;
            if (!(e.name[0] == L'.' && (n == 1 || (n == 2 && e.name[1] == L'.')))) f(e, n);
            if (!e.next) break;
            p += e.next;
        }
    }
    return true;
}
bool descend(DWORD attributes, DWORD tag) { return (attributes & FILE_ATTRIBUTE_DIRECTORY) && !((attributes & FILE_ATTRIBUTE_REPARSE_POINT) && IsReparseTagNameSurrogate(tag)); }

struct Chunk { Docs docs; std::vector<std::pair<u32, std::wstring>> folders; };   // 同一个文件夹的条目是连续的

struct Ref { u32 part = None, doc = 0; explicit operator bool() const { return part != None; } bool operator==(const Ref& o) const { return part == o.part && doc == o.doc; } };
constexpr u32 PartBase = 0, PartBig = 1, PartSmall = 2, PartFresh = 3, PartRoot = 4, PartChunk = 8;

struct Arena {      // 一次查询里拼路径用：文件夹的路径只拼一次
    struct Slot { Ref ref; u32 at, n; };
    std::vector<wchar_t> text; std::vector<Slot> memo; u32 used = 0;
    void reset() { if (memo.size() != 1024) memo.assign(1024, {}); else for (auto& s : memo) s.ref.part = None; used = 0; if (text.size() < 65536) text.resize(65536); }
};
thread_local Arena arena;

class Volume {
public:
    std::wstring root;                 // L"C:"
    std::wstring directory; const Kinds& kinds; int threads;
    SRWLOCK lock = SRWLOCK_INIT;
    std::shared_ptr<Segment> base; Pile added, baseGraves, bigGraves; std::vector<u32> smallDead; Grams deadGrams;
    std::vector<std::shared_ptr<Chunk>> chunks;       // 第一次建索引时已经找到的部分
    std::atomic<bool> stopping{ false }, rebuild{ false }, broken{ false };
    std::atomic<u32> found{ 0 }; std::atomic<int> phase{ 0 };      // 0 启动中 1 正在建 2 就绪 3 失败
    std::atomic<bool> walking{ false };           // 正在重新列全盘（可能已有旧索引可搜）
    ULONGLONG releasedAt = 0;
    std::atomic<ULONGLONG> usedAt{ 0 };      // 最近一次查询或打开窗口：这时跟得紧一些
    std::atomic<u64> updates{ 0 }; std::atomic<i64> buildMs{ 0 };
    u64 rootId = 0, journalId = 0, serial = 0, generation = 0; i64 usn = 0; bool journal = false;
    Handle volume; std::thread worker; HANDLE wake = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    struct Change { u64 id, parent; DWORD reason; };
    std::unordered_map<u64, std::pair<u64, DWORD>> touched; bool recording = false;
    std::vector<Change> backlog; i64 backlogFrom = 0;      // 一次来得太多的改动分片处理，新的先处理；backlogFrom：重放时要从日志的哪里开始
    ULONGLONG walkedAt = 0;
    // 磁盘满、内存不够时后台的合并会失败：保留现状，过一阵再试
    ULONGLONG settleAt = 0, mergeAt = 0;
    ULONGLONG later(ULONGLONG minutes) const { return GetTickCount64() + minutes * retryUnit; }
    bool lost = false;       // 有一段改动没跟上（日志被覆盖、关着的时候太久）：全盘重新核对完之前都算不一致，不能存断点
    std::thread helper; std::atomic<bool> helping{ false }, dropHelp{ false };      // 修补名单（patch）用，不耽误跟进改动

    Volume(std::wstring name, std::wstring folder, const Kinds& table, int count) : root(std::move(name)), directory(std::move(folder)), kinds(table), threads(count) {}
    ~Volume() { stop(); CloseHandle(wake); }
    bool active() const { return GetTickCount64() - usedAt < 30000 && usedAt; }
    DWORD pause(DWORD relaxed) const { return !backlog.empty() ? 0 : active() ? 150 : relaxed; }
    void start() { worker = std::thread([this] { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL); try { run(); } catch (...) { phase = 3; } }); }
    void stop() { stopping = true; SetEvent(wake); if (worker.joinable()) worker.join(); }

    // ---------------- 取条目 ----------------

    const Segment* segment(u32 part) const { return part == PartBase ? base.get() : part == PartBig ? added.big.get() : part == PartSmall ? added.small.get() : nullptr; }
    struct Item { const char* text; const u8* bits; u32 start, length; i64 size, time; u32 kind; u8 place; u64 id; };
    Item item(Ref r) const {
        if (const Segment* s = segment(r.part)) return { s->text, s->bits, s->start[r.doc], s->length(r.doc), s->size[r.doc], s->time[r.doc], s->kind[r.doc], s->place[r.doc], s->id(r.doc) };
        const Docs& d = r.part == PartFresh ? added.fresh : chunks[r.part - PartChunk]->docs;
        return { d.text.data(), d.bits.data(), d.start[r.doc], d.length(r.doc), d.size[r.doc], d.time[r.doc], d.category[r.doc], d.place[r.doc], d.id[r.doc] };
    }
    template<class F> void lookup(u64 id, F&& f) const {      // 还活着的条目，新的在前；硬链接有多条
        for (u32 i = 0; i < added.fresh.count(); i++) if (added.fresh.id[i] == id && !added.gone[i]) f(Ref{ PartFresh, i });
        for (u32 part : { PartSmall, PartBig, PartBase }) if (const Segment* s = segment(part)) s->findId(id, [&](u32 d) { if (!s->isDead(d)) f(Ref{ part, d }); });
    }
    Ref folder(u64 id) const {
        if (id == rootId) return { PartRoot, 0 };
        Ref r; lookup(id, [&](Ref x) { if (!r) r = x; }); return r;
    }
    u64 parentId(Ref r) const {
        if (r.part == PartFresh) return added.fresh.parent[r.doc];
        const Segment* s = segment(r.part);
        if (r.part != PartBase) return s->parentId[r.doc];
        return s->parent[r.doc] == None ? rootId : s->id(s->parent[r.doc]);
    }
    Ref parentOf(Ref r) const {
        if (r.part == PartBase) {
            u32 p = base->parent[r.doc];
            if (p == None) return { PartRoot, 0 };
            if (!base->isDead(p)) return { PartBase, p };
        }
        return folder(parentId(r));
    }
    // 文件夹的完整路径，末尾带反斜杠；取不到（上级已删除）时 n = 0
    std::pair<u32, u32> folderPath(Ref r, int depth) const {
        auto put = [&](const wchar_t* s, size_t n) { if (arena.used + n + 300 > arena.text.size()) arena.text.resize(arena.text.size() * 2 + n); if (n) memcpy(&arena.text[arena.used], s, n * 2); arena.used += static_cast<u32>(n); };
        if (!r || depth > 200) return { 0, 0 };
        auto& slot = arena.memo[(r.doc * 0x9e3779b1u ^ r.part * 0x85ebca6bu) >> 22];
        if (slot.ref == r) return { slot.at, slot.n };
        u32 at;
        if (r.part == PartRoot) { at = arena.used; put(root.c_str(), root.size()); put(L"\\", 1); }
        else {
            auto parent = folderPath(parentOf(r), depth + 1);
            if (!parent.second) return { 0, 0 };
            put(nullptr, 0); at = arena.used; if (arena.used + parent.second + 600 > arena.text.size()) arena.text.resize(arena.text.size() * 2);
            memcpy(&arena.text[at], &arena.text[parent.first], parent.second * 2ull); arena.used += parent.second;
            Item i = item(r); arena.used += static_cast<u32>(unfold(i.text + i.start, i.length, i.bits, i.start, &arena.text[arena.used])); arena.text[arena.used++] = L'\\';
        }
        slot = { r, at, arena.used - at };
        return { at, arena.used - at };
    }

    // ---------------- 查询 ----------------

    // 简单查询（一个词）：各部分的前几名合并。counts 是每个分类的数量。
    // resolved：结果还要和别的磁盘合并，键要填完整。
    void search(const Query& q, u32* counts, Hits& fast, std::vector<Hit>& slow, bool resolved) const {
        fast.n = 0; fast.raw = true;
        if (!base || !q.simple()) { general(q, counts, slow); return; }
        const std::string& text = q.terms[0].text; u32 m = static_cast<u32>(text.size());
        static thread_local Hits part;
        auto full = [&](const Hit& h) { const Segment& s = *segment(h.part); return q.recent ? recentKey(s.time[h.doc]) : relevanceKey(static_cast<u32>(h.key >> 48), s.rankOf(h.doc), h.doc); };
        auto resolve = [&](Hits& h) { if (h.raw) for (u32 i = 0; i < h.n; i++) h.items[i].key = full(h.items[i]); h.raw = false; };
        // 把 more 并进 fast。通常别的层只有几条：二分插入，只读用得到的几个名次
        auto join = [&](const Hit* more, u32 n) {
            if (fast.raw && n <= 6) {
                for (u32 j = 0; j < n; j++) {
                    Hit x = more[j]; u32 a = 0, b = fast.n;
                    while (a < b) { u32 mid = (a + b) / 2; const Hit& y = fast.items[mid]; Hit z = y; if (y.part == PartBase) z.key = full(y); if (z < x) a = mid + 1; else b = mid; }
                    if (a >= ListSize) continue;
                    u32 last = std::min(fast.n, ListSize - 1); memmove(fast.items + a + 1, fast.items + a, (last - a) * sizeof(Hit)); fast.items[a] = x; fast.n = last + 1;
                }
                return;
            }
            if (fast.raw) { for (u32 i = 0; i < fast.n; i++) if (fast.items[i].part == PartBase) fast.items[i].key = full(fast.items[i]); fast.raw = false; }
            Hit joined[ListSize]; u32 i = 0, j = 0, k = 0;
            while (k < ListSize && (i < fast.n || j < n)) joined[k++] = j >= n || (i < fast.n && !(more[j] < fast.items[i])) ? fast.items[i++] : more[j++];
            memcpy(fast.items, joined, k * sizeof(Hit)); fast.n = k;
        };
        auto merge = [&](const Segment& s, u32 id, const Range& g) {
            if (q.need > ListSize) { addCounts(s, g, counts, 1); collect(s, id, g, q, text, slow); return; }
            if (id == PartBase) { topOf(s, id, g, q, text, counts, fast); fast.n = std::min(fast.n, ListSize); return; }
            topOf(s, id, g, q, text, counts, part); if (!part.n) return;
            // 前面已经凑满一页：part 是按先后排好的，从第一个比页尾还靠后的起都用不上
            u32 n = std::min(part.n, ListSize);
            if (q.need && fast.n >= q.need) {
                Hit last = fast.items[q.need - 1]; if (fast.raw && last.part == PartBase) last.key = full(last);
                u32 k = 0; for (; k < n; k++) { if (part.raw) part.items[k].key = full(part.items[k]); if (!(part.items[k] < last)) break; }
                n = k;
            } else resolve(part);
            join(part.items, n);
        };
        u64 name = hashName(text.data(), m); base->prepare(text.data(), m, q.recent ? 0 : name);
        if (added.big || added.small || base->deadCount) {
            for (const Segment* s : { added.big.get(), added.small.get() }) if (s) s->prepare(text.data(), m, q.recent ? 0 : name);
            for (const Segment* s : { baseGraves.big.get(), baseGraves.small.get(), bigGraves.big.get(), bigGraves.small.get() }) if (s) s->prepare(text.data(), m, 0);
        }
        Range g = base->find(text.data(), m);
        if (g.size()) { if (base->deadCount && !exactCounts(*base, g)) subtractPile(baseGraves, text, counts); merge(*base, PartBase, g); }
        if (added.big) { g = added.big->find(text.data(), m); if (g.size()) { if (added.big->deadCount && !exactCounts(*added.big, g)) subtractPile(bigGraves, text, counts); merge(*added.big, PartBig, g); } }
        if (added.small) {
            g = added.small->find(text.data(), m); const Segment& s = *added.small;
            if (g.size()) { if (!exactCounts(s, g) && deadGrams.may(text.data(), m)) for (u32 d : smallDead) if (contains(s.name(d), s.length(d), text.data(), m)) counts[s.kind[d]]--; merge(s, PartSmall, g); }
        }
        if (added.fresh.count() && added.fresh.may(text.data(), m)) {
            const Docs& f = added.fresh; u32 d = 0; part.n = 0;
            static thread_local std::vector<Hit> hits; hits.clear();
            scanText(f.text.data(), f.text.size(), text.data(), m, [&](size_t at) {
                while (d + 1 < f.count() && f.start[d + 1] <= at) d++;
                if (!added.gone[d]) { counts[f.category[d]]++; if (q.accepts(f.category[d])) hits.push_back(hitIn(f, d, PartFresh, tierOf(f.text.data(), f.bits.data(), f.start[d], f.length(d), text), q)); }
                return static_cast<size_t>(f.start[d]) + f.length(d) + 1;
            });
            if (!hits.empty()) {
                std::sort(hits.begin(), hits.end());
                if (q.need > ListSize) slow.insert(slow.end(), hits.begin(), hits.end());
                else join(hits.data(), static_cast<u32>(std::min<size_t>(hits.size(), ListSize)));
            }
        }
        if (!slow.empty()) keep(slow, q.need);
        if (fast.raw && resolved) { for (u32 i = 0; i < fast.n; i++) if (fast.items[i].part == PartBase) fast.items[i].key = full(fast.items[i]); fast.raw = false; }
    }
    static Hit hitIn(const Docs& f, u32 d, u32 part, int tier, const Query& q) {
        return { q.recent ? recentKey(f.time[d]) : relevanceKey(bandFor(tier, f.place[d] >> 7), staticRank(f.place[d], characters(f.name(d), f.length(d)), f.time[d], now()), d), d, static_cast<u16>(part), 0 };
    }

    // 其余查询：几个词都要有、通配符、排除、扩展名、路径。先用最少见的那个词缩小范围，再逐个核对。
    struct PathMemo { std::vector<u8> known[PartRoot]; };
    bool pathMatch(Ref r, const std::string& term, PathMemo& memo, int depth) const {      // 完整路径里有没有 term
        if (!r || depth > 200) return false;
        if (r.part == PartRoot) return contains(rootFolded.data(), static_cast<u32>(rootFolded.size()), term.data(), term.size());
        bool cached = r.part < PartRoot; auto* list = cached ? &memo.known[r.part] : nullptr;
        if (list && list->empty()) list->assign(segment(r.part) ? segment(r.part)->count() : added.fresh.count(), 0);
        if (list && (*list)[r.doc]) return (*list)[r.doc] == 1;
        bool yes = r.part < PartChunk && pathMatch(parentOf(r), term, memo, depth + 1);
        if (!yes) {      // 跨过这一级的命中：最后一段是名字的开头，前面各段从下往上对
            Item i = item(r); size_t end = term.size(), cut = term.rfind('\\'); std::string_view tail(term.data() + cut + 1, end - cut - 1);
            if (i.length >= tail.size() && !memcmp(i.text + i.start, tail.data(), tail.size())) {
                Ref up = r.part < PartChunk ? parentOf(r) : Ref{}; yes = true;
                while (yes && cut != std::string::npos) {
                    size_t next = cut ? term.rfind('\\', cut - 1) : std::string::npos; std::string_view piece(term.data() + (next == std::string::npos ? 0 : next + 1), cut - (next == std::string::npos ? 0 : next + 1));
                    if (!up) { yes = false; break; }
                    std::string_view name; Item u{};
                    if (up.part == PartRoot) name = std::string_view(rootFolded.data(), 2); else { u = item(up); name = std::string_view(u.text + u.start, u.length); }
                    yes = next == std::string::npos ? name.size() >= piece.size() && name.substr(name.size() - piece.size()) == piece : name == piece;
                    if (next != std::string::npos && up.part == PartRoot) yes = false;
                    up = up.part == PartRoot ? Ref{} : parentOf(up); cut = next;
                }
            }
        }
        if (list) (*list)[r.doc] = yes ? 1 : 2;
        return yes;
    }
    std::string rootFolded;
    int judge(Ref r, const Query& q, std::vector<PathMemo>& memos) const {      // 不符合返回 0，否则返回档
        Item i = item(r); const char* name = i.text + i.start; int lowest = 4; bool literal = false;
        if (q.byExtension && i.kind != FolderCategory) {
            bool any = false;
            for (auto& e : q.extensions) if (i.length > e.size() && !memcmp(name + i.length - e.size(), e.data(), e.size())) { any = true; break; }
            if (!any) return 0;
        }
        for (size_t t = 0; t < q.terms.size(); t++) {
            const Term& term = q.terms[t]; int tier;
            if (term.kind == TermKind::Text) { tier = term.negate ? contains(name, i.length, term.text.data(), term.text.size()) : tierOf(i.text, i.bits, i.start, i.length, term.text); if (!term.negate) literal = true; }
            else if (term.kind == TermKind::Wildcard) tier = wildcard(term.text.data(), term.text.data() + term.text.size(), name, name + i.length) ? 1 : 0;
            else tier = pathMatch(r, term.text, memos[t], 0) ? 1 : 0;
            if (term.negate ? tier > 0 : tier == 0) return 0;
            if (!term.negate && term.kind == TermKind::Text) lowest = std::min(lowest, tier);
        }
        if (!literal) return 1;
        if (q.terms.size() > 1) if (int whole = tierOf(i.text, i.bits, i.start, i.length, q.whole)) return whole;
        return lowest;
    }
    void general(const Query& q, u32* counts, std::vector<Hit>& out) const {
        std::vector<PathMemo> memos(q.terms.size()); std::vector<Hit> hits; u32 seen = 0; i64 clock = now();
        auto offer = [&](Ref r) {
            if (!(++seen & 0x3fff) && q.cancelled()) throw QueryCancelled();
            int tier = judge(r, q, memos); if (!tier) return;
            Item i = item(r); counts[i.kind]++;
            if (!q.accepts(i.kind)) return;
            const Segment* s = segment(r.part);
            u16 rank = s ? s->rank[r.doc] : staticRank(i.place, characters(i.text + i.start, i.length), i.time, clock);
            hits.push_back({ q.recent ? recentKey(i.time) : relevanceKey(bandFor(tier, i.place >> 7), rank, r.doc), r.doc, static_cast<u16>(r.part), 0 });
            if (hits.size() >= std::max<size_t>(65536, q.need * 4ull)) keep(hits, q.need);
        };
        for (u32 part = PartBase; part <= PartSmall; part++) {
            const Segment* s = segment(part); if (!s) continue;
            std::vector<Range> ranges; u64 size = s->header.suffixes;
            for (auto& t : q.terms) if (!t.negate && t.kind != TermKind::Path && !q.literal(t).empty()) { Range g = s->find(q.literal(t).data(), static_cast<u32>(q.literal(t).size())); if (g.size() < size || !g.size()) { ranges.assign(1, g); size = g.size(); } }
            if (q.byExtension && q.category != FolderCategory) {
                std::vector<Range> byExt; u64 total = 0;
                for (auto& e : q.extensions) { byExt.push_back(s->find(e.data(), static_cast<u32>(e.size()))); total += byExt.back().size(); }
                // 按扩展名缩小范围时文件夹不在里面，数不到它们：只有明确只要文件时才能用
                if (total < size && q.category == AnyFile) { ranges = byExt; size = total; }
            }
            if (ranges.empty() && size) { for (u32 d = 0; d < s->count(); d++) if (!s->isDead(d)) offer({ part, d }); continue; }
            std::vector<u64> done(s->count() / 64 + 1);
            for (auto& g : ranges) for (u32 i = g.l; i < g.r; i++) { u32 d = docOf(s->entries[i]); u64 bit = 1ull << (d & 63); if (done[d >> 6] & bit) continue; done[d >> 6] |= bit; if (!s->isDead(d)) offer({ part, d }); }
        }
        for (u32 d = 0; d < added.fresh.count(); d++) if (!added.gone[d]) offer({ PartFresh, d });
        // 第一次建索引期间：直接扫已经找到的
        for (u32 c = 0; c < chunks.size(); c++) {
            const Docs& f = chunks[c]->docs;
            if (q.terms.empty() || q.terms[0].negate || q.terms[0].kind == TermKind::Path || q.literal(q.terms[0]).empty()) { for (u32 d = 0; d < f.count(); d++) offer({ PartChunk + c, d }); continue; }
            const std::string& text = q.literal(q.terms[0]); u32 d = 0;
            scanText(f.text.data(), f.text.size(), text.data(), text.size(), [&](size_t at) { d = static_cast<u32>(std::upper_bound(f.start.begin() + d, f.start.end(), static_cast<u32>(at)) - f.start.begin()) - 1; offer({ PartChunk + c, d }); return static_cast<size_t>(f.start[d]) + f.length(d) + 1; });
        }
        keep(hits, q.need); out.insert(out.end(), hits.begin(), hits.end());
    }
    // 一条结果的完整路径写进 arena；返回 (起点, 总长, 名字长)，取不到时总长为 0
    std::tuple<u32, u32, u32> path(const Hit& h) const {
        std::pair<u32, u32> parent;
        if (h.part >= PartChunk) {
            const Chunk& c = *chunks[h.part - PartChunk];
            auto f = std::upper_bound(c.folders.begin(), c.folders.end(), h.doc, [](u32 d, const auto& p) { return d < p.first; }) - 1;
            if (arena.used + f->second.size() + 600 > arena.text.size()) arena.text.resize(arena.text.size() * 2 + f->second.size());
            memcpy(&arena.text[arena.used], f->second.data(), f->second.size() * 2);
            parent = { arena.used, static_cast<u32>(f->second.size()) }; arena.used += parent.second;
        } else parent = folderPath(parentOf({ h.part, h.doc }), 0);
        if (!parent.second) return { 0, 0, 0 };
        if (arena.used + parent.second + 600 > arena.text.size()) arena.text.resize(arena.text.size() * 2);
        u32 at = arena.used; memcpy(&arena.text[at], &arena.text[parent.first], parent.second * 2ull); arena.used += parent.second;
        Item i = item({ h.part, h.doc }); u32 n = static_cast<u32>(unfold(i.text + i.start, i.length, i.bits, i.start, &arena.text[arena.used])); arena.used += n;
        return { at, parent.second + n, n };
    }

    // ---------------- 维护线程 ----------------

    void run() {
        rootFolded.clear(); fold(root.c_str(), root.size(), rootFolded); rootFolded += '\\';
        Handle top(CreateFileW((root + L"\\").c_str(), FILE_READ_ATTRIBUTES, 7, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr));
        BY_HANDLE_FILE_INFORMATION info{};
        if (!top || !GetFileInformationByHandle(top.h, &info)) { phase = 3; return; }
        rootId = static_cast<u64>(info.nFileIndexHigh) << 32 | info.nFileIndexLow; serial = info.dwVolumeSerialNumber;
        volume.h = CreateFileW((L"\\\\.\\" + root).c_str(), FILE_TRAVERSE | SYNCHRONIZE, 7, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr);
        USN_JOURNAL_DATA_V0 j{}; journal = queryJournal(j); if (journal) { journalId = j.UsnJournalID; usn = j.NextUsn; }
        lost = !load(j);
        if (base) { phase = 2; found = base->count(); assist(); }
        if (lost) walk();
        ULONGLONG checked = GetTickCount64();
        while (!stopping) {
            WaitForSingleObject(wake, pause(5000));
            if (stopping) break;
            if (broken.exchange(false)) { { Exclusive e(lock); reset(nullptr); } phase = 1; walk(); continue; }
            if (rebuild.exchange(false)) { walk(); continue; }
            if (journal) { follow(); if (lost && GetTickCount64() - walkedAt > 60000 && GetTickCount64() >= mergeAt) walk(); }
            else if (GetTickCount64() - walkedAt > 30 * 60000 && GetTickCount64() >= mergeAt) walk();
            if (base && !helping && GetTickCount64() - usedAt > 60000 && GetTickCount64() - releasedAt > 60000) { releasedAt = GetTickCount64(); release(); }
            if (base) settle();
            if (base && GetTickCount64() - checked > 10000) {
                checked = GetTickCount64(); assist();
                u32 recent = (added.big ? added.big->count() : 0) + (added.small ? added.small->count() : 0);
                i64 age = now() - base->header.built; u32 pending = std::max(recent, base->deadCount);
                bool old = age > 864000000000 && pending;      // 「最近改过」的加分每天更新一次
                // 十分钟没人搜索、插着电：攒了一些就先合并，下次打开时只有一层，最快。合并要重写整个索引，所以至少隔两小时
                SYSTEM_POWER_STATUS power{}; bool quiet = GetTickCount64() - std::max(usedAt.load(), startedAt) > quietTime;
                bool early = pending > IdleMerge && quiet && age > mergeGap && !(GetSystemPowerStatus(&power) && !power.ACLineStatus);
                if ((pending > mergeLimit() || old || early) && GetTickCount64() >= mergeAt) compact();
            }
        }
        if (helper.joinable()) helper.join();
        if (base && journal) save();
    }
    // 攒到这么多就合并：再多，查询要读的层变大，修补名单占的内存也跟着涨
    u32 mergeLimit() const { return std::max(50000u, base->count() / 16); }
    ULONGLONG assistedAt = 0, startedAt = GetTickCount64(); u32 missedBefore = 0;
    void assist() {
        if (helping || !base) return;
        u32 changed = base->deadCount - base->patchedAt + (added.big ? added.big->deadCount - added.big->patchedAt : 0), slow = missed;
        if (!changed || (slow == missedBefore && assistedAt && GetTickCount64() - assistedAt < (active() ? 60000u : 600000u))) return;
        assistedAt = GetTickCount64(); missedBefore = slow;
        if (helper.joinable()) helper.join();
        helping = true; int priority = GetThreadPriority(GetCurrentThread());
        helper = std::thread([this, priority, a = base, b = added.big] { SetThreadPriority(GetCurrentThread(), priority); Phase p("patch"); try { patch(a); patch(b); } catch (...) {} helping = false; });
    }
    bool queryJournal(USN_JOURNAL_DATA_V0& j) { DWORD n = 0; return volume && DeviceIoControl(volume.h, FSCTL_QUERY_USN_JOURNAL, nullptr, 0, &j, sizeof j, &n, nullptr); }

    // 读到日志末尾；中间有记录已经被覆盖就记下 lost，要重新列一遍目录
    void follow() { try { readChanges(); } catch (const std::exception&) { lost = true; } }
    void readChanges() {
        static thread_local std::vector<char> buffer(1 << 18);
        std::unordered_map<u64, std::pair<u64, DWORD>> batch; std::vector<u64> order;
        i64 from = usn;
        for (int round = 0; round < 64 && !stopping; round++) {
            READ_USN_JOURNAL_DATA_V0 r{}; r.StartUsn = usn; r.ReasonMask = 0xffffffff; r.UsnJournalID = journalId; DWORD n = 0;
            if (!DeviceIoControl(volume.h, ReadJournalUnprivileged, &r, sizeof r, buffer.data(), static_cast<DWORD>(buffer.size()), &n, nullptr)) {
                USN_JOURNAL_DATA_V0 j{}; if (queryJournal(j)) { journalId = j.UsnJournalID; usn = j.NextUsn; }
                lost = true; break;
            }
            if (n < 8) break;
            for (DWORD at = 8; at < n;) {
                auto& u = *reinterpret_cast<USN_RECORD_V2*>(&buffer[at]); at += u.RecordLength;
                constexpr DWORD names = USN_REASON_FILE_CREATE | USN_REASON_FILE_DELETE | USN_REASON_RENAME_NEW_NAME | USN_REASON_HARD_LINK_CHANGE;
                // 内容改动等文件关闭时再看一次；新建、改名、删除马上处理
                if (!(u.Reason & (names | USN_REASON_CLOSE))) continue;
                auto [f, fresh] = batch.try_emplace(u.FileReferenceNumber, u.ParentFileReferenceNumber, 0);
                if (fresh) order.push_back(u.FileReferenceNumber);
                f->second.first = u.ParentFileReferenceNumber; f->second.second |= u.Reason;
            }
            usn = *reinterpret_cast<USN*>(buffer.data());
            if (n < buffer.size() / 2) break;
        }
        if (recording) for (u64 id : order) { auto& [parent, reason] = batch[id]; auto& t = touched[id]; t = { parent, t.second | reason }; }
        if (!base) return;
        std::vector<Change> changes; for (u64 id : order) changes.push_back({ id, batch[id].first, batch[id].second });
        if (changes.size() > 1000 || stopping) defer(changes, from); else for (auto& c : changes) refresh(c.id, c.parent, c.reason, 0);
        for (auto t = GetTickCount64(); !backlog.empty() && !stopping && GetTickCount64() - t < 100;) { Change c = backlog.back(); backlog.pop_back(); refresh(c.id, c.parent, c.reason, 0); }
    }
    void defer(const std::vector<Change>& changes, i64 from) { if (changes.empty()) return; backlogFrom = backlog.empty() ? from : std::min(backlogFrom, from); backlog.insert(backlog.end(), changes.begin(), changes.end()); }

    struct Link { u64 parent; std::wstring name; };
    // 1 找到，0 已经不在，-1 打不开
    int inspect(u64 id, u64 parentHint, std::vector<Link>& links, i64& size, i64& time, bool& isFolder, DWORD& tagged) {
        FILE_ID_DESCRIPTOR d{}; d.dwSize = sizeof d; d.Type = FileIdType; d.FileId.QuadPart = static_cast<LONGLONG>(id);
        Handle h(OpenFileById(volume.h, &d, FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT));
        if (!h) { DWORD e = GetLastError(); return e == ERROR_INVALID_PARAMETER || e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND || e == ERROR_DELETE_PENDING ? 0 : -1; }
        BY_HANDLE_FILE_INFORMATION info{}; if (!GetFileInformationByHandle(h.h, &info)) return -1;
        isFolder = info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY; tagged = info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT;
        size = static_cast<i64>(static_cast<u64>(info.nFileSizeHigh) << 32 | info.nFileSizeLow);
        time = static_cast<i64>(static_cast<u64>(info.ftLastWriteTime.dwHighDateTime) << 32 | info.ftLastWriteTime.dwLowDateTime);
        if (!info.nNumberOfLinks) return 0;
        struct LinkEntry { ULONG next; LONGLONG parent; ULONG length; WCHAR name[1]; }; struct LinkList { ULONG needed, count; LinkEntry first; };
        static thread_local std::vector<char> buffer(65536); IO_STATUS_BLOCK io{};
        if (!isFolder && NtQueryInformationFile(h.h, &io, buffer.data(), static_cast<ULONG>(buffer.size()), static_cast<FILE_INFORMATION_CLASS>(46)) >= 0) {
            auto& list = *reinterpret_cast<LinkList*>(buffer.data()); auto* e = &list.first;
            for (ULONG i = 0; i < list.count; i++) { links.push_back({ static_cast<u64>(e->parent), std::wstring(e->name, e->length) }); if (!e->next) break; e = reinterpret_cast<LinkEntry*>(reinterpret_cast<char*>(e) + e->next); }
        }
        if (links.empty()) {
            static thread_local std::vector<wchar_t> name(32768); DWORD n = GetFinalPathNameByHandleW(h.h, name.data(), static_cast<DWORD>(name.size()), VOLUME_NAME_NONE);
            if (!n || n >= name.size()) return -1;
            std::wstring_view full(name.data(), n); size_t cut = full.rfind(L'\\'); if (cut == std::wstring_view::npos || cut + 1 == n) return -1;
            // 日志里的上级编号可能已经过时（积压时新的先处理，旧记录后到），上级一律按现在的路径取
            Handle up(CreateFileW((L"\\\\?\\" + root + std::wstring(full.substr(0, cut + 1))).c_str(), FILE_READ_ATTRIBUTES, 7, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr)); BY_HANDLE_FILE_INFORMATION above{};
            u64 parent = up && GetFileInformationByHandle(up.h, &above) ? static_cast<u64>(above.nFileIndexHigh) << 32 | above.nFileIndexLow : parentHint;
            links.push_back({ parent, std::wstring(full.substr(cut + 1)) });
        }
        return 1;
    }
    void kill(Ref r) {
        updates++;
        if (r.part == PartFresh) { added.gone[r.doc] = 1; added.goneCount++; return; }
        Segment& s = *const_cast<Segment*>(segment(r.part)); s.kill(r.doc);
        if (r.part == PartSmall) { smallDead.push_back(r.doc); deadGrams.add(s.name(r.doc), s.length(r.doc)); return; }
        Pile& graves = r.part == PartBase ? baseGraves : bigGraves;
        graves.fresh.addFolded(s.name(r.doc), s.length(r.doc), s.bits, s.start[r.doc], 0, 0, 0, 0, s.kind[r.doc], 0); graves.gone.push_back(0);
    }
    bool placeOf(u64 parent, u8& place, int depth) {
        if (parent == rootId) { place = 1; return true; }
        Ref r = folder(parent);
        if (!r && depth < 40) { refresh(parent, 0, 0, depth + 1); r = folder(parent); }
        if (!r) return false;
        Item i = item(r); place = placeUnder(i.place, i.text + i.start, i.length); return true;
    }
    void refresh(u64 id, u64 parentHint, DWORD reason, int depth) {
        if (id == rootId) return;
        std::vector<Ref> have; lookup(id, [&](Ref r) { have.push_back(r); });
        std::vector<Link> links; i64 size = 0, time = 0; bool isFolder = false; DWORD tagged = 0;
        int state = inspect(id, parentHint, links, size, time, isFolder, tagged);
        if (state < 0) {       // 按编号打不开：没有权限，或者已经删除、只是还被占用着。看原来的路径还在不在，再到所在文件夹里找
            links.clear(); auto pathOf = [&](u64 parent) { arena.reset(); auto [at, n] = folderPath(folder(parent), 0); return n ? L"\\\\?\\" + std::wstring(&arena.text[at], n) : std::wstring(); };
            bool known = false;
            for (Ref r : have) {
                std::wstring path = pathOf(parentId(r)); Item i = item(r); std::vector<wchar_t> name(i.length + 1); size_t n = unfold(i.text + i.start, i.length, i.bits, i.start, name.data());
                if (path.empty() || (GetFileAttributesW((path + std::wstring(name.data(), n)).c_str()) == INVALID_FILE_ATTRIBUTES && (GetLastError() == ERROR_FILE_NOT_FOUND || GetLastError() == ERROR_PATH_NOT_FOUND))) continue;
                links.push_back({ parentId(r), std::wstring(name.data(), n) }); if (!known) { known = true; size = i.size; time = i.time; isFolder = i.kind == FolderCategory; }
            }
            if (parentHint) if (std::wstring path = pathOf(parentHint); !path.empty()) {
                std::vector<char> buffer(65536);
                listDirectory(path, buffer, [&](DirectoryEntry& e, size_t n) {
                    if (static_cast<u64>(e.id.QuadPart) != id) return;
                    std::wstring name(e.name, n); size = e.end.QuadPart; time = e.written.QuadPart; isFolder = e.attributes & FILE_ATTRIBUTE_DIRECTORY; tagged = e.attributes & FILE_ATTRIBUTE_REPARSE_POINT;
                    if (std::none_of(links.begin(), links.end(), [&](const Link& l) { return l.parent == parentHint && l.name == name; })) links.push_back({ parentHint, name });
                });
            }
        }
        std::vector<char> used(have.size());
        std::vector<Link> missing;
        for (auto& link : links) {
            if (isFolder && !link.parent) { if (have.empty()) return; link.parent = parentId(have[0]); }
            std::string name; std::vector<u32> upper; fold(link.name.data(), link.name.size(), name, &upper); bool same = false;
            for (size_t k = 0; k < have.size() && !same; k++) {
                if (used[k]) continue;
                Item i = item(have[k]);
                if (parentId(have[k]) != link.parent || i.length != name.size() || memcmp(i.text + i.start, name.data(), name.size())) continue;
                std::vector<u32> old; for (u32 b = 0; b < i.length; b++) if (testBit(i.bits, i.start + static_cast<size_t>(b))) old.push_back(b);
                if (old != upper) continue;
                bool changed = !isFolder && (i.size != size || i.time != time);
                if (changed && have[k].part != PartFresh) continue;
                if (changed) { Exclusive e(lock); added.fresh.size[have[k].doc] = size; added.fresh.time[have[k].doc] = time; updates++; }
                used[k] = 1; same = true;
            }
            if (!same) missing.push_back(link);
        }
        std::vector<std::pair<Link, u8>> placed;
        for (auto& link : missing) { u8 place = 0; if (placeOf(link.parent, place, depth)) placed.push_back({ link, place }); }
        bool changes = !placed.empty(); for (char u : used) changes |= !u;
        if (!changes) return;
        {
            Exclusive e(lock);
            for (size_t k = 0; k < have.size(); k++) if (!used[k]) kill(have[k]);
            for (auto& [link, place] : placed) {
                added.fresh.add(link.name.data(), link.name.size(), id, link.parent, isFolder ? -1 : size, time, isFolder ? FolderCategory : kinds.of(link.name.data(), link.name.size()), place);
                added.gone.push_back(0); updates++;
            }
        }
        settle();
        // 从没有权限或没有索引的地方移进来的文件夹：里面的东西没有各自的记录，列一遍
        if (isFolder && !tagged && have.empty() && (reason & USN_REASON_RENAME_NEW_NAME) && !placed.empty() && depth < 40) adopt(id, depth);
    }
    void adopt(u64 id, int depth) {
        arena.reset(); auto [at, n] = folderPath(folder(id), 0); if (!n) return;
        std::wstring path = L"\\\\?\\" + std::wstring(&arena.text[at], n); std::vector<char> buffer(65536); std::vector<u64> inside;
        listDirectory(path, buffer, [&](DirectoryEntry& e, size_t) { inside.push_back(static_cast<u64>(e.id.QuadPart)); });
        for (u64 child : inside) { if (stopping) return; refresh(child, id, USN_REASON_RENAME_NEW_NAME, depth + 1); }
    }

    // ---------------- 分层合并 ----------------

    static void append(Docs& out, const Segment& s, const std::function<u64(u32)>& parentOf) {
        for (u32 d = 0; d < s.count(); d++) if (!s.isDead(d)) out.addFolded(s.name(d), s.length(d), s.bits, s.start[d], s.id(d), parentOf ? parentOf(d) : s.parentId[d], s.size[d], s.time[d], s.kind[d], s.place[d]);
    }
    static void append(Docs& out, const Docs& f, const std::vector<u8>& gone) {
        for (u32 d = 0; d < f.count(); d++) if (!gone[d]) out.addFolded(f.name(d), f.length(d), f.bits.data(), f.start[d], f.id[d], f.parent[d], f.size[d], f.time[d], f.category[d], f.place[d]);
    }
    Header stamp(i64 position) const { Header h{}; h.journal = journalId; h.usn = position; h.categoryHash = kinds.hash; h.volume = serial; h.rootId = rootId; return h; }
    std::wstring temporary() { static std::atomic<u32> n{ 0 }; return directory + L"\\layer-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(n++) + L".tmp"; }
    std::shared_ptr<Segment> make(Docs& docs, bool countsOnly) {
        if (!docs.count()) return nullptr;
        auto s = std::make_shared<Segment>(); bool file = docs.count() > SmallLimit;
        s->build(docs, file ? temporary() : std::wstring(), true, false, countsOnly, file ? threads : 1, stamp(usn), &stopping);
        return s;
    }
    // graves：piles 对应的已删除名字，合并 big 时一起清空
    void flush(Pile& p, bool countsOnly, bool everything) {
        Docs docs; if (p.small) append(docs, *p.small, nullptr); append(docs, p.fresh, p.gone);
        // big 越大，合并一次越贵：等 small 攒到它的八分之一
        bool large = everything || docs.count() > std::max(SmallLimit, p.big ? p.big->count() / 8 : 0);
        if (large && p.big) append(docs, *p.big, nullptr);
        auto made = make(docs, countsOnly); std::shared_ptr<Segment> oldBig, oldSmall; Docs oldFresh;
        Exclusive e(lock);
        oldSmall = std::move(p.small); if (large) { oldBig = std::move(p.big); p.big = made; p.small = nullptr; } else p.small = made;
        std::swap(oldFresh, p.fresh); p.gone.clear(); p.goneCount = 0;
        if (&p == &added) { smallDead.clear(); deadGrams = {}; if (large) bigGraves.clear(); }
    }
    void settle() {
        if (stopping || GetTickCount64() < settleAt) return;
        u32 limit = active() ? FreshLimit : IdleFreshLimit;
        try {
            if (added.fresh.count() >= limit || smallDead.size() >= limit) flush(added, false, false);
            if (baseGraves.fresh.count() >= limit) flush(baseGraves, true, false);
            if (bigGraves.fresh.count() >= limit) { if (bigGraves.small && bigGraves.small->count() >= SmallLimit) flush(added, false, true); else flush(bigGraves, true, false); }
        } catch (const Cancelled&) {} catch (const std::exception&) { settleAt = later(1); }      // 没合并成的还在 fresh 里，照样搜得到
    }
    void reset(std::shared_ptr<Segment> next) { base = std::move(next); added.clear(); baseGraves.clear(); bigGraves.clear(); smallDead.clear(); deadGrams = {}; chunks.clear(); }

    // 上级目录可能改过名、移动过：重新算每个条目的层数和是否在杂项目录里，去掉上级已经不在的
    void settlePlaces(Docs& docs) {
        u32 n = docs.count(); std::vector<std::pair<u64, u32>> folders;
        for (u32 i = 0; i < n; i++) if (docs.category[i] == FolderCategory) folders.push_back({ docs.id[i], i });
        std::sort(folders.begin(), folders.end());
        std::vector<u8> inside(n), state(n);       // inside：这个文件夹里面的条目的 place；0 表示还没算，255 表示上级不在
        auto find = [&](u64 id) { auto f = std::lower_bound(folders.begin(), folders.end(), std::pair<u64, u32>{ id, 0 }); return f == folders.end() || f->first != id ? None : f->second; };
        std::function<u8(u64, int)> under = [&](u64 id, int depth) -> u8 {
            if (id == rootId) return 1;
            u32 f = find(id); if (f == None || depth > 200) return 255;
            if (!inside[f]) { u8 up = under(docs.parent[f], depth + 1); inside[f] = up == 255 ? 255 : placeUnder(up, docs.name(f), docs.length(f)); }
            return inside[f];
        };
        bool orphans = false;
        for (u32 i = 0; i < n; i++) { u8 p = under(docs.parent[i], 0); if (p == 255) { orphans = true; state[i] = 1; } else docs.place[i] = p; }
        if (orphans) { Docs kept; kept.reserve(n, docs.text.size()); append(kept, docs, state); docs = std::move(kept); }
    }
    std::wstring fileName(u64 gen) const { wchar_t s[64]; swprintf_s(s, L"\\%08llx-%llu.idx", serial, gen); return directory + s; }
    // 建新的 base；写完、映射好才换上去。position：docs 反映的是日志到哪里为止的状态
    std::shared_ptr<Segment> makeBase(Docs& docs, i64 position) {
        settlePlaces(docs);
        auto s = std::make_shared<Segment>(); s->build(docs, fileName(generation + 1), false, true, false, threads, stamp(position), &stopping);
        generation++; return s;
    }
    // 在另一个线程里建，这里照常跟进改动；期间变过的文件记在 touched 里，换上新索引后再核对一遍。调用前 recording 已经打开
    void replaceBase(Docs& docs, i64 position) {
        std::shared_ptr<Segment> made; std::exception_ptr error; std::atomic<bool> done{ false }; int priority = GetThreadPriority(GetCurrentThread());
        {
            Phase p("build"); std::thread builder([&] { SetThreadPriority(GetCurrentThread(), priority); try { made = makeBase(docs, position); } catch (...) { error = std::current_exception(); } done = true; SetEvent(wake); });
            while (!done) { WaitForSingleObject(wake, pause(500)); if (journal && !stopping && !done) follow(); }
            builder.join();
        }
        if (error) { recording = false; touched.clear(); std::rethrow_exception(error); }
        dropHelp = true; if (helper.joinable()) helper.join(); dropHelp = false;      // 旧索引的名单马上作废，不等它算完
        if (journal) follow();
        std::shared_ptr<Segment> carried, buried;
        try { if (base) {      // 旧索引一直跟着改动，期间变过的直接从旧索引带过去，换上的那一刻就是最新的
            Docs live, dead;
            for (auto& [id, t] : touched) {
                std::vector<u32> old; made->findId(id, [&](u32 d) { old.push_back(d); });
                for (u32 d : old) { made->kill(d); dead.addFolded(made->name(d), made->length(d), made->bits, made->start[d], 0, 0, 0, 0, made->kind[d], 0); }
                lookup(id, [&](Ref r) { Item i = item(r); live.addFolded(i.text + i.start, i.length, i.bits, i.start, id, parentId(r), i.size, i.time, i.kind, i.place); });
            }
            carried = make(live, false); buried = make(dead, true);
        } } catch (...) { std::wstring unused = made->storage.path; made.reset(); DeleteFileW(unused.c_str()); throw; }
        std::vector<Change> changes; if (!base) for (auto& [id, t] : touched) changes.push_back({ id, t.first, t.second });
        install(made, carried, buried); recording = false; touched.clear(); defer(changes, position);
    }
    void install(std::shared_ptr<Segment> next, std::shared_ptr<Segment> carried = nullptr, std::shared_ptr<Segment> buried = nullptr) {
        std::shared_ptr<Segment> old; Pile a, b, c;
        { Exclusive e(lock); old = std::move(base); std::swap(a, added); std::swap(b, baseGraves); std::swap(c, bigGraves); reset(std::move(next)); added.big = std::move(carried); baseGraves.big = std::move(buried); }
        if (old) { std::wstring name = old->storage.path; old.reset(); DeleteFileW(name.c_str()); }
        found = base->count(); phase = 2;
        DeleteFileW((directory + stateName()).c_str());
        HeapCompact(GetProcessHeap(), 0);      // 列目录和合并用掉的内存还给系统
    }
    void compact() {
        try {
            auto started = GetTickCount64(); recording = true; touched.clear(); i64 position = usn; Docs docs; docs.reserve(base->count() + 65536, base->header.textBytes + (4u << 20));
            append(docs, *base, [&](u32 d) { u32 p = base->parent[d]; return p == None ? rootId : base->id(p); });
            if (added.big) append(docs, *added.big, nullptr);
            if (added.small) append(docs, *added.small, nullptr);
            append(docs, added.fresh, added.gone);
            replaceBase(docs, position); buildMs = static_cast<i64>(GetTickCount64() - started);
        } catch (const Cancelled&) { recording = false; } catch (const std::exception&) { recording = false; mergeAt = later(30); }
    }

    // 列一遍全盘。期间改动照常跟进：已有索引的直接更新旧索引，同时记下编号，新索引建好后再核对一遍。
    void walk() {
        auto started = GetTickCount64(); walkedAt = started; if (!base) phase = 1;
        recording = true; touched.clear(); i64 position = usn;
        // 没列完就退出或失败：原来有缺口的还是有缺口
        walking = true; struct Done { Volume& v; bool before, complete = false; ~Done() { v.walking = false; if (!complete) v.lost |= before; } } finished{ *this, lost }; lost = false;
        struct Work { std::wstring path; u64 id; u8 place; };
        std::vector<Work> pending{ { L"\\\\?\\" + root + L"\\", rootId, 1 } }; std::mutex m; std::condition_variable cv; int busy = 0; bool done = false;
        std::vector<std::shared_ptr<Chunk>> all; found = base ? found.load() : 0; bool first = !base;
        auto publish = [&](std::shared_ptr<Chunk>& c) { if (!c->docs.count()) return; { std::lock_guard g(m); all.push_back(c); } if (first) { Exclusive e(lock); chunks.push_back(c); } if (first) found += c->docs.count(); c = std::make_shared<Chunk>(); };
        Phase p("walk"); std::vector<std::thread> pool; int priority = first ? THREAD_PRIORITY_BELOW_NORMAL : THREAD_PRIORITY_LOWEST;
        std::atomic<int> alive{ threads }; std::atomic<bool> failed{ false };
        for (int t = 0; t < threads; t++) pool.emplace_back([&] {
            SetThreadPriority(GetCurrentThread(), priority);
            try {
            std::vector<char> buffer(1 << 17); auto chunk = std::make_shared<Chunk>(); std::vector<Work> more; bool holding = false;
            for (;;) {
                Work w;
                {
                    std::unique_lock g(m);
                    if (holding) { busy--; holding = false; }
                    cv.wait(g, [&] { return done || stopping || !pending.empty() || !busy; });
                    if (done || stopping || pending.empty()) { done = true; cv.notify_all(); break; }
                    w = std::move(pending.back()); pending.pop_back(); busy++; holding = true;
                }
                more.clear();
                chunk->folders.push_back({ chunk->docs.count(), w.path.substr(4) });
                listDirectory(w.path, buffer, [&](DirectoryEntry& e, size_t n) {
                    bool isFolder = e.attributes & FILE_ATTRIBUTE_DIRECTORY; u64 id = static_cast<u64>(e.id.QuadPart);
                    chunk->docs.add(e.name, n, id, w.id, isFolder ? -1 : e.end.QuadPart, e.written.QuadPart, isFolder ? FolderCategory : kinds.of(e.name, n), w.place);
                    if (descend(e.attributes, e.tag)) { u32 d = chunk->docs.count() - 1; more.push_back({ w.path + std::wstring(e.name, n) + L"\\", id, placeUnder(w.place, chunk->docs.name(d), chunk->docs.length(d)) }); }
                });
                if (chunk->docs.count() >= 8192) publish(chunk);
                if (!more.empty()) { { std::lock_guard g(m); for (auto& x : more) pending.push_back(std::move(x)); } cv.notify_all(); }
            }
            publish(chunk);
            } catch (const std::exception&) { failed = true; std::lock_guard g(m); done = true; cv.notify_all(); }
            alive--;
        });
        while (alive && !stopping) { WaitForSingleObject(wake, pause(500)); if (journal) follow(); }
        for (auto& t : pool) t.join();
        if (stopping) { recording = false; return; }
        try {
            if (failed) throw std::bad_alloc();
            Docs docs; size_t count = 0, chars = 0; for (auto& c : all) { count += c->docs.count(); chars += c->docs.text.size(); }
            docs.reserve(count, chars); std::vector<u8> none;
            for (auto& c : all) { none.assign(c->docs.count(), 0); append(docs, c->docs, none); if (!first) c.reset(); }
            all.clear();
            replaceBase(docs, position); finished.complete = true;
        } catch (const Cancelled&) { return; }
        catch (const std::exception&) { recording = false; mergeAt = later(10); lost = true; if (!base) phase = 3; return; }
        assist();
        buildMs = static_cast<i64>(GetTickCount64() - started); walkedAt = GetTickCount64();
    }

    // 一分钟没人搜索：把索引占的物理内存还给系统（文件还在系统缓存里，下次打开由 PaneIndexWarm 读回来）
    void release() { for (const Segment* s : { base.get(), added.big.get() }) if (s) s->storage.unload(); }

    // 名次靠前、刚改过的文件最容易再被改动：结点预先算好的名单里已删除的多了就不够一页。
    // 提前找出这样的结点，重算一份更长的（只在维护线程里做，算好再换上去）。
    void patch(const std::shared_ptr<Segment>& s) {
        if (!s || !s->header.nodes) return;
        std::unordered_map<u32, std::vector<u32>> made; { Exclusive e(lock); s->patchedAt = s->deadCount; }
        struct Shared { SRWLOCK& l; explicit Shared(SRWLOCK& x) : l(x) { AcquireSRWLockShared(&l); } ~Shared() { ReleaseSRWLockShared(&l); } };
        auto weak = [&](const u32* list, u32 n, u32 full) { if (n < full) return false; u32 alive = 0; for (u32 i = 0; i < n; i++) alive += !s->isDead(docOf(list[i])); return alive < 56; };
        std::vector<std::pair<u64, u32>> best; std::string text;
        auto redo = [&](const Node& node, u32 key, u32 category, bool recent) {
            if (auto old = s->patches.find(key); old != s->patches.end() && !weak(old->second.data(), static_cast<u32>(old->second.size()), PatchSize)) return;
            if (recent) {
                text.assign(s->text + s->suffixes[node.l], node.depth); u32 matches = 0; for (u32 c = 0; c < Categories; c++) if (!category || c == category) matches += node.counts[c];
                recentOf(*s, node.l, node.r, text.data(), node.depth, category, matches, PatchSize, best); auto& out = made[key]; for (auto& b : best) out.push_back(b.second); return;
            }
            best.clear(); u64 limit = ~0ull;
            auto trim = [&] { std::sort(best.begin(), best.end()); size_t k = 0; std::unordered_set<u32> seen; for (auto& b : best) { if (k == PatchSize) break; if (seen.insert(docOf(b.second)).second) best[k++] = b; } best.resize(k); if (k == PatchSize) limit = best.back().first; };
            for (u32 i = node.l; i < node.r; i++) {
                u32 e = s->entries[i], d = docOf(e); if (e >= limit || (category && categoryOf(e) != category) || s->isDead(d)) continue;
                if (e < limit) { best.push_back({ e, e }); if (best.size() == PatchSize * 8) trim(); }
            }
            trim(); auto& out = made[key]; for (auto& b : best) out.push_back(b.second);
        };
        for (u32 i = 0; i < s->header.nodes && !stopping && !dropHelp; i++) {
            Shared hold(lock); const Node& node = s->nodes[i]; const u32* list = s->lists + node.lists;
            if (weak(list, node.relevant, ListSize)) redo(node, i * 32, 0, false);
            if (weak(list + node.relevant, node.recent, ListSize)) redo(node, i * 32 + 16, 0, true);
            if (node.wide) { const Wide& w = s->wides[node.wide - 1]; for (u32 k = 0; k < Categories * 2; k++) if (weak(s->lists + w.lists[k], w.sizes[k], ListSize)) redo(node, i * 32 + (k < Categories ? k : 16 + k - Categories), k % Categories, k >= Categories); }
        }
        if (made.empty()) return;
        // 分小批换上去：不用复制整张表，查询每次只等几微秒；换下来的在锁外释放
        { Exclusive e(lock); s->patches.reserve(s->patches.size() + made.size()); }
        for (auto at = made.begin(); at != made.end();) { Exclusive e(lock); for (int k = 0; k < 64 && at != made.end(); k++, ++at) std::swap(s->patches[at->first], at->second); }
    }

    // ---------------- 保存与恢复 ----------------
    // 退出时把 base 之后的改动存下来；下次启动日志还接得上就不用重新列目录。

    std::wstring stateName() const { wchar_t s[32]; swprintf_s(s, L"\\%08llx.state", serial); return s; }
    struct StateHeader { char magic[8]; u64 generation, journal, categoryHash; i64 usn; u64 words, docs, chars, bits, hash; };
    template<class T> static void put(std::string& out, const T* p, size_t n) { out.append(reinterpret_cast<const char*>(p), n * sizeof(T)); }
    void save() {
        if (lost) return;
        Docs docs; if (added.big) append(docs, *added.big, nullptr); if (added.small) append(docs, *added.small, nullptr); append(docs, added.fresh, added.gone);
        std::string body; u32 n = docs.count(); put(body, base->dead.data(), base->dead.size()); put(body, docs.text.data(), docs.text.size()); put(body, docs.bits.data(), docs.bits.size()); put(body, docs.start.data(), n);
        put(body, docs.id.data(), n); put(body, docs.parent.data(), n); put(body, docs.size.data(), n); put(body, docs.time.data(), n); put(body, docs.category.data(), n); put(body, docs.place.data(), n);
        StateHeader h{ {'P','A','N','E','S','T','A','2'}, generation, journalId, kinds.hash, backlog.empty() ? usn : backlogFrom, base->dead.size(), n, docs.text.size(), docs.bits.size(), hashName(body.data(), static_cast<u32>(body.size())) };
        std::wstring path = directory + stateName();
        bool written = false;
        { Handle f(CreateFileW((path + L".tmp").c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr)); DWORD a = 0, b = 0; written = f && WriteFile(f.h, &h, sizeof h, &a, nullptr) && WriteFile(f.h, body.data(), static_cast<DWORD>(body.size()), &b, nullptr) && b == body.size(); }
        if (written) MoveFileExW((path + L".tmp").c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING);
    }
    // 返回 true 表示索引和磁盘接得上，不用重新列目录
    bool load(const USN_JOURNAL_DATA_V0& j) {
        wchar_t prefix[32]; swprintf_s(prefix, L"%08llx-", serial); std::vector<u64> gens; WIN32_FIND_DATAW f{};
        HANDLE h = FindFirstFileW((directory + L"\\" + prefix + L"*.idx").c_str(), &f);
        if (h != INVALID_HANDLE_VALUE) { do gens.push_back(_wcstoui64(f.cFileName + wcslen(prefix), nullptr, 10)); while (FindNextFileW(h, &f)); FindClose(h); }
        std::sort(gens.rbegin(), gens.rend()); std::shared_ptr<Segment> s;
        for (u64 g : gens) {
            generation = std::max(generation, g);
            if (!s) { auto c = std::make_shared<Segment>(); if (c->open(fileName(g)) && c->header.categoryHash == kinds.hash && c->header.volume == serial && c->header.rootId == rootId) { s = c; continue; } }
            DeleteFileW(fileName(g).c_str());
        }
        if (!s) return false;
        i64 from = s->header.usn; bool sameJournal = journal && s->header.journal == j.UsnJournalID;
        std::wstring path = directory + stateName(); std::string raw;
        { Handle state(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr)); LARGE_INTEGER n{}; if (state && GetFileSizeEx(state.h, &n) && n.QuadPart < (1ll << 30)) { raw.resize(static_cast<size_t>(n.QuadPart)); DWORD got = 0; if (!ReadFile(state.h, raw.data(), static_cast<DWORD>(raw.size()), &got, nullptr) || got != raw.size()) raw.clear(); } }
        DeleteFileW(path.c_str());
        { Exclusive e(lock); base = s; }
        generation = std::max(generation, 1ull);
        StateHeader head{}; if (raw.size() >= sizeof head) memcpy(&head, raw.data(), sizeof head);
        u64 n = head.docs; u64 expect = sizeof head + head.words * 8 + head.chars + head.bits + n * (4 + 8 * 4 + 2);
        if (!memcmp(head.magic, "PANESTA2", 8) && s->storage.path == fileName(head.generation) && head.categoryHash == kinds.hash && head.words == s->dead.size() && raw.size() == expect &&
            hashName(raw.data() + sizeof head, static_cast<u32>(raw.size() - sizeof head)) == head.hash) {
            const char* p = raw.data() + sizeof head; auto take = [&](auto& v, size_t count) { v.resize(count); memcpy(v.data(), p, count * sizeof v[0]); p += count * sizeof v[0]; };
            std::vector<u64> dead; take(dead, static_cast<size_t>(head.words)); Docs docs, graves; size_t k = static_cast<size_t>(n);
            take(docs.text, static_cast<size_t>(head.chars)); take(docs.bits, static_cast<size_t>(head.bits)); take(docs.start, k); take(docs.id, k); take(docs.parent, k); take(docs.size, k); take(docs.time, k); take(docs.category, k); take(docs.place, k);
            for (u32 d = 0; d < s->count(); d++) if (dead[d >> 6] >> (d & 63) & 1) graves.addFolded(s->name(d), s->length(d), s->bits, s->start[d], 0, 0, 0, 0, s->kind[d], 0);
            u32 killed = graves.count(); auto big = make(docs, false), buried = make(graves, true);
            Exclusive e(lock); s->dead = std::move(dead); s->deadCount = killed; added.big = big; baseGraves.big = buried; from = head.usn;
            sameJournal = journal && head.journal == j.UsnJournalID;
        }
        if (sameJournal && from >= j.FirstUsn) { usn = from; walkedAt = GetTickCount64(); return true; }
        return false;
    }
};

// ---------------- 全局 ----------------

struct State { Kinds kinds; std::vector<std::unique_ptr<Volume>> volumes; };
SRWLOCK gate = SRWLOCK_INIT; std::unique_ptr<State> state;
i64 ticks() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }
i64 nanoseconds(i64 from) { static const i64 hz = [] { LARGE_INTEGER f; QueryPerformanceFrequency(&f); return f.QuadPart; }(); return (ticks() - from) * 1000000000 / hz; }
}

using namespace fileindex;

struct PaneIndexRequest { const wchar_t* text; const wchar_t* extensions; int category, recent, offset, count; HANDLE cancel; };
struct PaneIndexRow { long long size, time; unsigned path; unsigned short pathLength, nameLength; int category; };
struct PaneIndexPage { int total, counts[12], rows, building, found; long long lookupNs, totalNs; };
struct PaneIndexStatus { int state, items, volumes; long long updates, diskBytes, buildMs; };

namespace {
// 索引文件所在的磁盘出错时读映射会抛结构化异常；不能让它带崩整个程序，标记损坏后重建。
int searchGuarded(Volume& v, const Query& q, u32* counts, Hits& fast, std::vector<Hit>& slow, bool resolved) {
    __try { v.search(q, counts, fast, slow, resolved); return 1; }
    __except (GetExceptionCode() == EXCEPTION_IN_PAGE_ERROR || GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) { return 0; }
}
int query(const PaneIndexRequest& r, PaneIndexPage& page, PaneIndexRow* rows, wchar_t* text, unsigned capacity, i64 started) {
    if (!state) return 0;
    static thread_local Query q; if (r.extensions || !parsePlain(r.text, q)) q = parse(r.text, r.extensions);
    q.recent = r.recent != 0; q.cancel = r.cancel; q.need = static_cast<u32>(std::max(0, r.offset) + std::max(0, r.count));
    if (r.category) q.category = static_cast<u32>(r.category);
    if (q.terms.empty() && !q.byExtension && !q.category) return 1;
    static thread_local Hits part, joined; static thread_local std::vector<Hit> slow, all; all.clear(); joined.n = 0; u32 counts[Categories]{};
    auto& volumes = state->volumes; bool single = volumes.size() == 1; const Hit* hits = nullptr; size_t n = 0;
    struct Shared { Volume* held[26]; u32 n = 0; ~Shared() { while (n) ReleaseSRWLockShared(&held[--n]->lock); } } shared;
    for (u32 i = 0; i < volumes.size(); i++) {
        Volume& v = *volumes[i]; AcquireSRWLockShared(&v.lock); shared.held[shared.n++] = &v; slow.clear();
        if (!searchGuarded(v, q, counts, part, slow, !single)) { v.broken = true; SetEvent(v.wake); return -1; }
        if (v.phase != 2) page.building = 1;
        v.usedAt = GetTickCount64();
        page.found += static_cast<int>(v.found);
        if (single && slow.empty()) { hits = part.items; n = part.n; }
        else { for (u32 k = 0; k < part.n; k++) { part.items[k].volume = static_cast<u16>(i); all.push_back(part.items[k]); } for (auto& h : slow) { h.volume = static_cast<u16>(i); all.push_back(h); } }
    }
    if (!hits) { std::sort(all.begin(), all.end()); hits = all.data(); n = all.size(); }
    for (u32 c = 0; c < Categories; c++) { page.counts[c] = static_cast<int>(std::max(0, static_cast<int>(counts[c]))); }
    int total = 0; for (u32 c = 0; c < Categories; c++) if (q.accepts(c)) total += page.counts[c];
    int every = 0; for (int c : page.counts) every += c; page.counts[0] = every; page.total = total;
    page.lookupNs = nanoseconds(started);
    if (!rows) { page.rows = static_cast<int>(std::min<size_t>(n > static_cast<size_t>(r.offset) ? n - r.offset : 0, r.count)); return 1; }
    arena.reset(); unsigned used = 0;
    for (size_t i = static_cast<size_t>(r.offset); i < n && page.rows < r.count; i++) {
        const Volume& v = *volumes[hits[i].volume]; auto [at, length, name] = v.path(hits[i]);
        if (!length || length > 32767) continue;
        if (used + length > capacity) return 2;
        auto item = v.item({ hits[i].part, hits[i].doc }); memcpy(text + used, &arena.text[at], length * 2ull);
        rows[page.rows++] = { item.kind == FolderCategory ? -1 : item.size, item.time, used, static_cast<unsigned short>(length), static_cast<unsigned short>(name), static_cast<int>(item.kind) }; used += length;
    }
    if (arena.text.size() > (4u << 20)) { arena.text.clear(); arena.text.shrink_to_fit(); }
    page.totalNs = nanoseconds(started);
    return 1;
}
}

// directory：索引放哪里；categories：各分类的扩展名；drives：L"C:D:"，空表示全部固定 NTFS 磁盘
API int PaneIndexStart(const wchar_t* directory, const wchar_t* categories, const wchar_t* drives, int threads) {
    try {
        Exclusive e(gate); if (state) return 1;
        auto s = std::make_unique<State>(); s->kinds.parse(categories);
        CreateDirectoryW(directory, nullptr);
        WIN32_FIND_DATAW f{}; HANDLE h = FindFirstFileW((std::wstring(directory) + L"\\layer-*.tmp").c_str(), &f);
        if (h != INVALID_HANDLE_VALUE) { do DeleteFileW((std::wstring(directory) + L"\\" + f.cFileName).c_str()); while (FindNextFileW(h, &f)); FindClose(h); }
        if (threads <= 0) threads = std::clamp(static_cast<int>(std::thread::hardware_concurrency() / 2), 1, 4);
        DWORD mask = GetLogicalDrives();
        for (int i = 0; i < 26; i++) if (mask >> i & 1) {
            wchar_t name[] = { static_cast<wchar_t>(L'A' + i), L':', 0 }, rootName[] = { name[0], L':', L'\\', 0 }, system[32]{};
            if (drives && *drives && !wcsstr(drives, name)) continue;
            if (GetDriveTypeW(rootName) != DRIVE_FIXED || !GetVolumeInformationW(rootName, nullptr, 0, nullptr, nullptr, nullptr, system, 32) || wcscmp(system, L"NTFS")) continue;
            s->volumes.push_back(std::make_unique<Volume>(name, directory, s->kinds, threads));
        }
        state = std::move(s); for (auto& v : state->volumes) v->start();
        return state->volumes.empty() ? 0 : 1;
    } catch (...) { return -1; }
}
API void PaneIndexStop() {
    std::unique_ptr<State> old; { AcquireSRWLockShared(&gate); if (state) for (auto& v : state->volumes) { v->stopping = true; SetEvent(v->wake); } ReleaseSRWLockShared(&gate); }
    { Exclusive e(gate); old = std::move(state); }
}
API int PaneIndexQuery(const PaneIndexRequest* request, PaneIndexPage* page, PaneIndexRow* rows, wchar_t* text, unsigned capacity) {
    i64 started = ticks(); *page = {};
    AcquireSRWLockShared(&gate); int result;
    try { result = query(*request, *page, rows, text, capacity, started); } catch (const QueryCancelled&) { result = -3; } catch (...) { result = -1; }
    ReleaseSRWLockShared(&gate); return result;
}
// 同上，参数展开；返回 1 成功，2 text 放不下，-3 已取消，其余失败
API int PaneIndexSearch(const wchar_t* text, const wchar_t* extensions, int category, int recent, int offset, int count, HANDLE cancel, PaneIndexPage* page, PaneIndexRow* rows, wchar_t* paths, unsigned capacity) {
    PaneIndexRequest r{ text, extensions, category, recent, offset, count, cancel }; return PaneIndexQuery(&r, page, rows, paths, capacity);
}
API int PaneIndexGetStatus(PaneIndexStatus* out) {
    *out = {}; AcquireSRWLockShared(&gate);
    if (state) {
        int worst = 2;
        for (auto& v : state->volumes) {
            int p = v->phase; if (p == 2 && v->walking) p = 1;
            if (p != 2) worst = p == 3 ? (worst == 2 ? 3 : worst) : 1;
            out->volumes++; out->items += static_cast<int>(v->found); out->updates += static_cast<i64>(v->updates); out->buildMs = std::max<i64>(out->buildMs, v->buildMs);
            AcquireSRWLockShared(&v->lock);
            for (const Segment* s : { v->base.get(), v->added.big.get(), v->baseGraves.big.get(), v->bigGraves.big.get() }) if (s) out->diskBytes += static_cast<i64>(s->storage.bytes());
            ReleaseSRWLockShared(&v->lock);
        }
        out->state = state->volumes.empty() ? 3 : worst;
    }
    ReleaseSRWLockShared(&gate); return out->state;
}
API void PaneIndexRebuild() { AcquireSRWLockShared(&gate); if (state) for (auto& v : state->volumes) { v->rebuild = true; SetEvent(v->wake); } ReleaseSRWLockShared(&gate); }
// 打开启动器时调用：把查表要用的页提前读进内存
API void PaneIndexWarm() {
    AcquireSRWLockShared(&gate);
    if (state) for (auto& v : state->volumes) {
        AcquireSRWLockShared(&v->lock);
        if (auto* s = v->base.get()) {
            WIN32_MEMORY_RANGE_ENTRY r[] = { { const_cast<u32*>(s->pairs), 65537 * 4 }, { const_cast<u64*>(s->samples), (s->header.suffixes / 16 + 1ull) * 8 }, { const_cast<ShortKey*>(s->shortKeys), (s->header.shortMask + 1ull) * sizeof(ShortKey) },
                { const_cast<Node*>(s->nodes), s->header.nodes * sizeof(Node) }, { const_cast<u32*>(s->lists), s->header.lists * 4ull } };
            PrefetchVirtualMemory(GetCurrentProcess(), 5, r, 0);
            volatile char sink = 0; for (auto& x : r) for (size_t i = 0; i < x.NumberOfBytes; i += 4096) sink = static_cast<const char*>(x.VirtualAddress)[i];
            (void)sink;
        }
        ReleaseSRWLockShared(&v->lock);
        v->usedAt = GetTickCount64(); SetEvent(v->wake);      // 顺便马上跟进一次改动，不等下一秒
    }
    ReleaseSRWLockShared(&gate);
}
