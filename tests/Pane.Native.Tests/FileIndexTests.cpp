// 文件名索引的测试和基准。
//   FileIndexTests.exe model [种子] [秒数]      随机增删改，和逐个扫描的参照实现逐条比对
//   FileIndexTests.exe bench <索引目录> [磁盘]  真实磁盘：建索引、查询耗时、和全表扫描比较
//   FileIndexTests.exe live <索引目录> <试验目录> [磁盘]  新建、改名、移动、删除后多久能搜到
#define _CRT_SECURE_NO_WARNINGS
#include <array>
#include <cstdio>
#define FILEINDEX_TRACE
#include "../../src/Pane.Native/FileIndex.cpp"
#include <cstdio>
#include <map>
#include <psapi.h>
#include <random>
#include <set>
#pragma comment(lib, "psapi.lib")
#pragma comment(lib, "user32.lib")

#ifdef COUNT_HEAP      // 数没有释放的分配：碎片会让私有内存起伏，这个数不会
#include <new>
static std::atomic<long long> liveBlocks{ 0 };
void* operator new(size_t n) { if (void* p = malloc(n ? n : 1)) { liveBlocks++; return p; } throw std::bad_alloc(); }
void operator delete(void* p) noexcept { if (p) { liveBlocks--; free(p); } }
void operator delete(void* p, size_t) noexcept { operator delete(p); }
static long long blocks() { return liveBlocks; }
#else
static long long blocks() { return 0; }
#endif
static int failures = 0;
#define CHECK(x, ...) do { if (!(x)) { if (failures++ < 20) { printf("FAIL %d %s ", __LINE__, #x); printf(__VA_ARGS__); printf("\n"); } } } while (0)

struct Row { std::wstring name; u64 id, parent; i64 size, time; u32 kind; u8 place; };
struct Model {
    std::mt19937_64 rng; Kinds kinds; Volume v; std::vector<Row> rows; std::vector<u64> folders; u64 nextId = 100;
    explicit Model(u64 seed, const std::wstring& dir) : rng(seed), v(L"C:", dir, kinds, 4) {
        kinds.parse(L"doc docx|xls|ppt|pdf|txt md cs|jpg png|mp4|mp3|zip|exe"); v.rootId = 5; v.serial = 0x1234; v.rootFolded = "c:\\"; folders.push_back(5);
    }
    u64 pick(u64 n) { return rng() % n; }
    std::wstring word() {
        static const wchar_t* words[] = { L"report", L"Report", L"as", L"AS", L"aaa", L"index", L"Index", L"test", L"main", L"报价", L"合同", L"İx", L"é", L"É", L"ß", L"\xd83d\xde00", L"a", L"b", L"node", L"v2", L"２", L"Ω", L"x" };
        return words[pick(std::size(words))];
    }
    std::wstring name() {
        static const wchar_t* seps[] = { L"", L"", L"-", L"_", L".", L" ", L"，", L"(" }; static const wchar_t* exts[] = { L".txt", L".PDF", L".docx", L".js", L"", L".tar.zip", L".png" };
        std::wstring s = word(); for (u64 i = pick(4); i; i--) s += seps[pick(std::size(seps))] + word();
        return s + exts[pick(std::size(exts))];
    }
    Row make(bool folder) {
        Row r{ name(), nextId++, folders[pick(folders.size())], static_cast<i64>(pick(1 << 20)), now() - static_cast<i64>(pick(60ull * 86400)) * 10000000, 0, 0 };
        if (pick(20) == 0) r.name = L"node_modules"; if (pick(40) == 0) r.name = L"." + r.name;
        r.kind = folder ? FolderCategory : kinds.of(r.name.data(), r.name.size()); if (folder) r.size = -1;
        return r;
    }
    void add(bool folder) {
        Row r = make(folder); u8 place = 0; if (!v.placeOf(r.parent, place, 99)) return; r.place = place;
        v.added.fresh.add(r.name.data(), r.name.size(), r.id, r.parent, r.size, r.time, r.kind, r.place); v.added.gone.push_back(0);
        rows.push_back(r); if (folder) folders.push_back(r.id); v.settle();
    }
    void remove(size_t i) {
        std::vector<Ref> have; v.lookup(rows[i].id, [&](Ref r) { have.push_back(r); }); CHECK(have.size() == 1, "id %llu copies %zu", rows[i].id, have.size());
        for (Ref r : have) v.kill(r); rows[i] = rows.back(); rows.pop_back(); v.settle();
    }
    void touch(size_t i) {
        Row r = rows[i]; remove(i); r.time = now() - static_cast<i64>(pick(1000)) * 10000000; r.size++;
        v.added.fresh.add(r.name.data(), r.name.size(), r.id, r.parent, r.size, r.time, r.kind, r.place); v.added.gone.push_back(0); rows.push_back(r); v.settle();
    }
    void base(size_t n) {
        Docs docs; for (size_t i = 0; i < n; i++) { Row r = make(i < n / 20); if (r.kind == FolderCategory) folders.push_back(r.id); rows.push_back(r); docs.add(r.name.data(), r.name.size(), r.id, r.parent, r.size, r.time, r.kind, 1); }
        v.install(v.makeBase(docs, 0)); places();
    }
    void places() { for (auto& r : rows) { u8 p = 0; v.placeOf(r.parent, p, 99); r.place = p; } }
    std::wstring query() {
        if (rows.empty()) return L"a";
        const auto& n = rows[pick(rows.size())].name; size_t a = pick(n.size()), m = 1 + pick(std::min<size_t>(n.size() - a, pick(3) ? 4 : 30)); std::wstring q = n.substr(a, m);
        if (q[0] >= 0xdc00 && q[0] < 0xe000) q = L"as"; if (q.back() >= 0xd800 && q.back() < 0xdc00) q.pop_back(); if (q.empty()) q = L"index";
        if (pick(5) == 0) for (auto& c : q) if (c < 128) c = static_cast<wchar_t>(towupper(c));
        if (pick(8) == 0) q = n; if (pick(20) == 0) q += L"zq"; return q;
    }
    std::string pathOf(const Row& r, const std::map<u64, const Row*>& byId) { std::string s; std::wstring p = r.name; u64 up = r.parent; while (up != 5) { auto f = byId.find(up); if (f == byId.end()) return ""; p = f->second->name + L"\\" + p; up = f->second->parent; } fold((L"C:\\" + p).data(), p.size() + 3, s); return s; }
    void compare(const std::wstring& text, u32 category, bool recent, u32 need, const wchar_t* ext = nullptr) {
        Query q = parse(text.c_str(), ext); q.category = category ? category : q.category; q.recent = recent; q.need = need; if (q.terms.empty()) return;
        u32 counts[Categories]{}; static Hits fast; std::vector<Hit> slow; v.search(q, counts, fast, slow, true);
        std::vector<Hit> got(fast.items, fast.items + fast.n); got.insert(got.end(), slow.begin(), slow.end());
        std::map<u64, const Row*> byId; bool paths = false; for (auto& t : q.terms) paths |= t.kind == TermKind::Path; if (paths) for (auto& r : rows) if (r.kind == FolderCategory) byId[r.id] = &r;
        std::vector<u64> keys; u32 want[Categories]{}; std::map<u64, u64> keyOf;
        for (auto& r : rows) {
            std::string f; std::vector<u32> upper; fold(r.name.data(), r.name.size(), f, &upper); std::vector<u8> bits(f.size() / 8 + 1); for (u32 p : upper) setBit(bits.data(), p); f += '\0';
            u32 n = static_cast<u32>(f.size() - 1); int lowest = 4; bool ok = true, literal = false;
            if (q.byExtension && r.kind != FolderCategory) { bool any = false; for (auto& e : q.extensions) any |= n > e.size() && !f.compare(n - e.size(), e.size(), e); ok = any; }
            for (auto& t : q.terms) {
                int tier = t.kind == TermKind::Text ? tierOf(f.data(), bits.data(), 0, n, t.text) : t.kind == TermKind::Wildcard ? wildcard(t.text.data(), t.text.data() + t.text.size(), f.data(), f.data() + n) : pathOf(r, byId).find(t.text) != std::string::npos;
                if (t.negate ? tier > 0 : !tier) { ok = false; break; } if (!t.negate && t.kind == TermKind::Text) { literal = true; lowest = std::min(lowest, tier); }
            }
            if (!ok) continue;
            int tier = !literal ? 1 : lowest; if (literal && q.terms.size() > 1) if (int w = tierOf(f.data(), bits.data(), 0, n, q.whole)) tier = w;
            want[r.kind]++; if (!q.accepts(r.kind)) continue;
            u64 key = recent ? recentKey(r.time) : relevanceKey(bandFor(tier, r.place >> 7), staticRank(r.place, characters(f.data(), n), r.time, now()), 0); keys.push_back(key); keyOf[r.id] = key;
        }
        std::sort(keys.begin(), keys.end()); std::string shown; fold(text.data(), text.size(), shown);
        if (ext) shown += " [ext]"; for (u32 c = 0; c < Categories; c++) if (!(c == FolderCategory && q.byExtension && q.category == AnyFile)) CHECK(want[c] == counts[c], "count q='%s' cat=%u want=%u got=%u", shown.c_str(), c, want[c], counts[c]);
        size_t expected = std::min<size_t>(need, keys.size()); CHECK(got.size() >= expected, "rows q='%s' cat=%u recent=%d want=%zu got=%zu", shown.c_str(), category, recent, expected, got.size());
        std::set<u64> seen;
        for (size_t i = 0; i < std::min(expected, got.size()); i++) {
            u64 id = v.item({ got[i].part, got[i].doc }).id, key = recent ? got[i].key : got[i].key & ~0xffffffffull; auto f = keyOf.find(id);
            CHECK(seen.insert(id).second, "duplicate q='%s'", shown.c_str()); CHECK(f != keyOf.end(), "wrong row q='%s' cat=%u", shown.c_str(), category);
            CHECK(key == keys[i], "order q='%s' cat=%u recent=%d need=%u at=%zu want=%llx got=%llx", shown.c_str(), category, recent, need, i, keys[i], key);
        }
    }
    void checks(int n) {
        for (int i = 0; i < n; i++) {
            std::wstring q = query(); u32 cat = pick(3) ? 0 : static_cast<u32>(1 + pick(11)); if (pick(15) == 0) cat = AnyFile; u32 need = pick(6) ? 50 : 300;
            switch (pick(12)) {
            case 0: q += L" " + query(); break; case 1: q = L"*" + query() + L"*"; break; case 2: q += L" !" + word(); break; case 3: q = L"\"" + q + L"\""; break; case 4: q += L" ext:pdf;docx"; break;
            case 5: q = rows[pick(rows.size())].name.substr(0, 2) + L"\\" + rows[pick(rows.size())].name.substr(0, 1); break; case 6: q = L"node_modules\\" + q.substr(0, 1); break;
            }
            bool odd = false; for (wchar_t c : q) odd |= c >= 0xd800 && c < 0xe000; if (odd && q.find(L'\\') != std::wstring::npos) continue;
            compare(q, cat, pick(4) == 0, need, pick(12) ? nullptr : L"txt;png");
        }
    }
};
static double since(ULONGLONG t) { return (GetTickCount64() - t) / 1000.0; }

int model(u64 seed, double seconds) {
    wchar_t temp[MAX_PATH]; GetTempPathW(MAX_PATH, temp); std::wstring dir = std::wstring(temp) + L"pane-index-test-" + std::to_wstring(GetCurrentProcessId()); CreateDirectoryW(dir.c_str(), nullptr);
    // 名次里「最近改过」的加分在建索引时定下来；参照实现现算。固定时钟，免得测试期间有文件正好跨过 1 / 7 / 30 天
    fixedClock = 0; fixedClock = now(); struct Reset { ~Reset() { fixedClock = 0; } } reset;
    size_t rounds = 0, queries = 0; auto start = GetTickCount64();
    while (since(start) < seconds && failures < 20) {
        Model m(seed + rounds, dir); m.base(rounds % 3 == 0 ? 60 : rounds % 3 == 1 ? 3000 : 40000); m.checks(200);
        for (int k = 0; k < 6 && since(start) < seconds; k++) {
            for (int i = 0; i < (k == 3 ? 3000 : 300); i++) { u64 op = m.pick(10); if (op < 5 || m.rows.size() < 20) m.add(m.pick(12) == 0); else { size_t at = m.pick(m.rows.size()); if (m.rows[at].kind == FolderCategory) continue; op < 8 ? m.touch(at) : m.remove(at); } }
            if (k & 1) { m.v.patch(m.v.base); m.v.patch(m.v.added.big); } m.checks(m.rows.size() > 10000 ? 40 : 150); queries += 150;
        }
        m.v.compact(); m.places(); m.checks(60); rounds++;
        // 磁盘上什么都没有
        { Model none(seed, dir); none.base(0); Query q = parse(L"a", nullptr); q.need = 50; u32 counts[Categories]{}; static Hits fast; std::vector<Hit> slow; none.v.search(q, counts, fast, slow, true); CHECK(!fast.n && slow.empty(), "hits in an empty index"); none.add(true); none.add(false); none.v.flush(none.v.added, false, true); none.checks(20); std::wstring made = none.v.base->storage.path; none.v.reset(nullptr); }
        m.v.reset(nullptr);
    }
    WIN32_FIND_DATAW f{}; HANDLE h = FindFirstFileW((dir + L"\\*").c_str(), &f); do DeleteFileW((dir + L"\\" + f.cFileName).c_str()); while (FindNextFileW(h, &f)); FindClose(h); RemoveDirectoryW(dir.c_str());
    printf("model seed=%llu rounds=%zu queries~%zu failures=%d\n", seed, rounds, queries, failures); return failures != 0;
}

static const wchar_t* kinds_ = L"doc docx odt rtf wps pages|xls xlsx xlsm csv ods et numbers|ppt pptx odp dps key|pdf|txt md markdown log json xml yaml yml toml ini cfg conf c cpp h hpp cs js mjs ts tsx jsx py java go rs rb php html htm css scss sql sh ps1 bat cmd|jpg jpeg png gif bmp webp svg ico tif tiff heic avif psd|mp4 mkv mov avi wmv flv webm m4v m2ts|mp3 wav flac aac m4a ogg wma opus|zip rar 7z tar gz bz2 xz tgz iso cab|exe msi lnk appx msix";
static void memory(const char* when) { PROCESS_MEMORY_COUNTERS_EX p{}; GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&p), sizeof p); printf("%s: private=%.0f MB ws=%.0f MB peakws=%.0f MB\n", when, p.PrivateUsage / 1e6, p.WorkingSetSize / 1e6, p.PeakWorkingSetSize / 1e6); }
static bool ready(double limit) { auto t = GetTickCount64(); PaneIndexStatus s{}; int last = 0; while (since(t) < limit) { PaneIndexGetStatus(&s); if (s.state == 2) return true; if (s.state == 3) return false; if (static_cast<int>(since(t)) / 10 > last) { last = static_cast<int>(since(t)) / 10; printf("  building: %d items, %.0f s\n", s.items, since(t)); fflush(stdout); } Sleep(20); } return false; }

int bench(const wchar_t* dir, const wchar_t* drives) {
    auto t = GetTickCount64(); if (PaneIndexStart(dir, kinds_, drives, 4) != 1) { printf("start failed\n"); return 1; }
    if (!ready(170)) { printf("not ready\n"); PaneIndexStop(); return 1; }
    PaneIndexStatus s{}; PaneIndexGetStatus(&s); printf("ready after %.2f s, items=%d disk=%.0f MB\n", since(t), s.items, s.diskBytes / 1e6); memory("ready");
    Volume& v = *state->volumes[0];
    { AcquireSRWLockShared(&v.lock); auto& h = v.base->header; printf("suffixes=%u nodes=%u lists=%u wides=%u names=%u shortmask=%u\n", h.suffixes, h.nodes, h.lists, h.wides, h.names, h.shortMask); ReleaseSRWLockShared(&v.lock); }
    // 查询样本：真实文件名里随机截取的片段，加常见输入
    std::mt19937_64 rng(7); std::vector<std::wstring> texts; std::string all; std::vector<std::vector<std::wstring>> sets(6);
    { AcquireSRWLockShared(&v.lock); auto& b = *v.base; all.assign(b.text, b.header.textBytes);
      for (int len = 1; len <= 5; len++) while (sets[len - 1].size() < 2000) { u32 d = static_cast<u32>(rng() % b.count()), n = b.length(d), want = len == 5 ? 8 : len; if (n < want) continue; u32 at = static_cast<u32>(rng() % (n - want + 1)); bool ascii = true; std::wstring q; for (u32 i = 0; i < want; i++) { char c = b.name(d)[at + i]; ascii &= c > 32 && c != '"' && c != '!' && c != '*' && c != '?' && c != '\\'; q += static_cast<wchar_t>(c); } if (ascii && q.find(L':') == std::wstring::npos) sets[len - 1].push_back(q); }
      while (sets[5].size() < 2000) { u32 d = static_cast<u32>(rng() % b.count()); wchar_t name[600]; size_t n = unfold(b.name(d), b.length(d), b.bits, b.start[d], name); std::wstring q(name, n); if (q.find(L' ') == std::wstring::npos && q.find(L'!') == std::wstring::npos) sets[5].push_back(q); }
      ReleaseSRWLockShared(&v.lock); }
    const char* labels[] = { "1 char", "2 chars", "3 chars", "4 chars", "8 chars", "full name" };
    std::vector<PaneIndexRow> rows(50); std::vector<wchar_t> text(1 << 18); double overall = 0; int groups = 0; Sleep(12000); missed = 0;
    LARGE_INTEGER hz; QueryPerformanceFrequency(&hz);
    auto measure = [&](const std::vector<std::wstring>& set, bool fill, int category, int recent) {
        std::vector<double> us; us.reserve(set.size());
        for (auto& q : set) { PaneIndexRequest r{ q.c_str(), nullptr, category, recent, 0, 50, nullptr }; PaneIndexPage p; LARGE_INTEGER a, b; QueryPerformanceCounter(&a); int ok = PaneIndexQuery(&r, &p, fill ? rows.data() : nullptr, text.data(), static_cast<unsigned>(text.size())); QueryPerformanceCounter(&b); if (ok != 1) printf("query failed %d\n", ok); us.push_back((b.QuadPart - a.QuadPart) * 1e6 / hz.QuadPart); }
        std::vector<double> sorted = us; std::sort(sorted.begin(), sorted.end()); double sum = 0; for (double x : us) sum += x;
        return std::array<double, 4>{ sum / us.size(), sorted[us.size() / 2], sorted[us.size() * 99 / 100], sorted.back() };
    };
    for (int pass = 0; pass < 2; pass++) for (int i = 0; i < 6; i++) {
        auto a = measure(sets[i], false, 0, 0), b = measure(sets[i], true, 0, 0);
        printf("%s %-9s lookup avg=%.2f p50=%.2f p99=%.2f max=%.0f us | with 50 full paths avg=%.1f p50=%.1f p99=%.1f us\n", pass ? "warm " : "first", labels[i], a[0], a[1], a[2], a[3], b[0], b[1], b[2]);
        if (pass) { overall += a[0]; groups++; }
    }
    auto c = measure(sets[1], false, 5, 0), m = measure(sets[1], false, 0, 1), mc = measure(sets[2], false, 6, 1);
    printf("category avg=%.2f p99=%.2f | recent avg=%.2f p99=%.2f | both avg=%.2f p99=%.2f us\n", c[0], c[2], m[0], m[2], mc[0], mc[2]);
    // 对照：同一台机器上把所有名字扫一遍（Everything 一类做法的下限，单线程，只计数不排序）
    for (const char* q : { "as", "report", "index.js" }) { LARGE_INTEGER a, b; size_t hits = 0, n = strlen(q); double least = 1e9; for (int k = 0; k < 5; k++) { hits = 0; QueryPerformanceCounter(&a); scanText(all.data(), all.size(), q, n, [&](size_t at) { hits++; return at + 1; }); QueryPerformanceCounter(&b); least = std::min(least, (b.QuadPart - a.QuadPart) * 1e3 / hz.QuadPart); } printf("full scan '%s' hits=%zu %.2f ms\n", q, hits, least); }
    printf("lists missed=%u patches=%zu dead=%u\n", missed.load(), v.base->patches.size(), v.base->deadCount); printf("overall lookup avg=%.2f us\n", overall / groups);
    for (const wchar_t* q : { L"as", L"report", L"pane" }) { PaneIndexRequest r{ q, nullptr, 0, 0, 0, 5, nullptr }; PaneIndexPage p; PaneIndexQuery(&r, &p, rows.data(), text.data(), static_cast<unsigned>(text.size())); printf("'%ls' total=%d lookup=%lldns all=%lldns\n", q, p.total, p.lookupNs, p.totalNs); }
    memory("after queries"); auto stopAt = GetTickCount64(); PaneIndexStop(); printf("stop %.2f s\n", since(stopAt));
    t = GetTickCount64(); PaneIndexStart(dir, kinds_, drives, 4); ready(60); printf("restart ready after %.3f s\n", since(t)); Sleep(1500); { PaneIndexStatus x{}; PaneIndexGetStatus(&x); printf("restart walk needed=%d\n", state->volumes[0]->recording); } PaneIndexStop();
    return 0;
}

int profile(const wchar_t* dir) {
    if (PaneIndexStart(dir, kinds_, L"", 4) != 1 || !ready(200)) { PaneIndexStop(); return 1; } Sleep(6000); SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST); Volume& v = *state->volumes[0]; std::mt19937_64 rng(7); LARGE_INTEGER hz; QueryPerformanceFrequency(&hz);
    printf("dead=%u patches=%zu big=%u small=%u fresh=%u graves=%u/%u/%u\n", v.base->deadCount, v.base->patches.size(), v.added.big ? v.added.big->count() : 0, v.added.small ? v.added.small->count() : 0, v.added.fresh.count(), v.baseGraves.big ? v.baseGraves.big->count() : 0, v.baseGraves.small ? v.baseGraves.small->count() : 0, v.baseGraves.fresh.count());
    for (u32 len : { 1u, 2u, 3u, 4u, 8u }) {
        std::vector<std::wstring> texts; std::vector<Query> qs; AcquireSRWLockShared(&v.lock);
        while (qs.size() < 1000) { u32 d = static_cast<u32>(rng() % v.base->count()), n = v.base->length(d); if (n < len) continue; u32 at = static_cast<u32>(rng() % (n - len + 1)); std::wstring w; bool ok = true; for (u32 i = 0; i < len; i++) { char c = v.base->name(d)[at + i]; ok &= c > 32; w += static_cast<wchar_t>(c); } Query q; if (!ok || !parsePlain(w.c_str(), q)) continue; q.need = 50; qs.push_back(q); texts.push_back(w); }
        static Hits hits; std::vector<Hit> slow; u32 counts[Categories]{}; u64 sum = 0;
        auto run = [&](const char* what, auto&& f) { double least = 1e9; for (int k = 0; k < 5; k++) { LARGE_INTEGER a, b; QueryPerformanceCounter(&a); for (size_t i = 0; i < qs.size(); i++) f(i); QueryPerformanceCounter(&b); least = std::min(least, (b.QuadPart - a.QuadPart) * 1e6 / hz.QuadPart / qs.size()); } printf("  %-10s %.2f us\n", what, least); };
        printf("%u chars\n", len); size_t nodes = 0, rows = 0; for (auto& q : qs) { Range g = v.base->find(q.terms[0].text.data(), len); nodes += g.node != nullptr; rows += g.size(); } printf("  in nodes %zu of %zu, mean range %zu\n", nodes, qs.size(), rows / qs.size());
        run("find", [&](size_t i) { sum += v.base->find(qs[i].terms[0].text.data(), len).l; });
        run("top", [&](size_t i) { auto& t = qs[i].terms[0].text; Range g = v.base->find(t.data(), len); topOf(*v.base, 0, g, qs[i], t, counts, hits); sum += hits.n; });
        run("exact", [&](size_t i) { v.base->exact(qs[i].terms[0].text.data(), len, [&](u32 d) { sum += d; return (++sum & 63) != 0; }); });
        run("graves", [&](size_t i) { subtractPile(v.baseGraves, qs[i].terms[0].text, counts); });
        run("search", [&](size_t i) { slow.clear(); v.search(qs[i], counts, hits, slow, false); sum += hits.n; });
        ReleaseSRWLockShared(&v.lock);
        run("api", [&](size_t i) { PaneIndexRequest r{ texts[i].c_str(), nullptr, 0, 0, 0, 50, nullptr }; PaneIndexPage p; PaneIndexQuery(&r, &p, nullptr, nullptr, 0); sum += p.total; });
        printf("  missed=%u (%llu)\n", missed.exchange(0), sum & 1);
    }
    PaneIndexStop(); return 0;
}

int live(const wchar_t* dir, const std::wstring& where) {
    if (PaneIndexStart(dir, kinds_, L"", 4) != 1 || !ready(200)) { PaneIndexStop(); return 1; } Sleep(3000);
    std::wstring tag = L"paneprobe" + std::to_wstring(GetTickCount64()), root = where + L"\\" + tag; std::vector<PaneIndexRow> rows(50); std::vector<wchar_t> text(1 << 16);
    auto paths = [&](const std::wstring& q) { PaneIndexRequest r{ q.c_str(), nullptr, 0, 0, 0, 50, nullptr }; PaneIndexPage p; std::map<std::wstring, i64> out; int ok = PaneIndexQuery(&r, &p, rows.data(), text.data(), static_cast<unsigned>(text.size())); CHECK(ok == 1, "query %d", ok); for (int i = 0; i < p.rows; i++) out[std::wstring(&text[rows[i].path], rows[i].pathLength)] = rows[i].size; CHECK(static_cast<int>(out.size()) <= p.total, "total %d rows %zu", p.total, out.size()); return out; };
    auto expect = [&](const char* what, const std::wstring& q, std::map<std::wstring, i64> want, double limit = 8) { auto t = GetTickCount64(); std::map<std::wstring, i64> got; do { got = paths(q); if (got == want) break; Sleep(20); } while (since(t) < limit); printf("  %-28s %s after %llu ms\n", what, got == want ? "ok" : "WRONG", GetTickCount64() - t); if (got != want) { failures++; for (auto& [p, s] : got) printf("     got %ls %lld\n", p.c_str(), s); for (auto& [p, s] : want) printf("     want %ls %lld\n", p.c_str(), s); } };
    auto write = [](const std::wstring& p, const char* s) { HANDLE h = CreateFileW(p.c_str(), GENERIC_WRITE, 0, nullptr, OPEN_ALWAYS, 0, nullptr); SetFilePointer(h, 0, nullptr, FILE_END); DWORD n; WriteFile(h, s, static_cast<DWORD>(strlen(s)), &n, nullptr); CloseHandle(h); };
    std::wstring a = root + L"\\Dir A", b = root + L"\\Dir B", f = a + L"\\" + tag + L"-File.TXT";
    CreateDirectoryW(root.c_str(), nullptr); expect("create folder", tag, { { root, -1 } });
    CreateDirectoryW(a.c_str(), nullptr); CreateDirectoryW(b.c_str(), nullptr); write(f, "12345"); expect("create file", tag, { { root, -1 }, { f, 5 } });
    write(f, "678"); expect("grow file", tag + L"-", { { f, 8 } });
    std::wstring g = a + L"\\" + tag + L"-renamed.md"; MoveFileW(f.c_str(), g.c_str()); expect("rename file", tag + L"-", { { g, 8 } });
    std::wstring u = a + L"\\" + tag + L"-RENAMED.md"; MoveFileW(g.c_str(), u.c_str()); expect("change case only", tag + L"-", { { u, 8 } });
    std::wstring m = b + L"\\" + tag + L"-RENAMED.md"; MoveFileW(u.c_str(), m.c_str()); expect("move file", tag + L"-", { { m, 8 } });
    std::wstring c = root + L"\\目录 C"; MoveFileW(b.c_str(), c.c_str()); std::wstring n = c + L"\\" + tag + L"-RENAMED.md"; expect("rename parent folder", tag + L"-", { { n, 8 } });
    std::wstring l = a + L"\\" + tag + L"-link.md"; CreateHardLinkW(l.c_str(), n.c_str(), nullptr); expect("hard link", tag + L"-", { { n, 8 }, { l, 8 } });
    DeleteFileW(n.c_str()); expect("delete one link", tag + L"-", { { l, 8 } });
    DeleteFileW(l.c_str()); expect("delete file", tag + L"-", {});
    // 一次来一大批：新的先处理，最里面的文件会比外面的文件夹先轮到
    { std::wstring deep = a, leaf; for (int i = 0; i < 1500; i++) write(a + L"\\" + std::to_wstring(i) + L".bulk", "x"); for (int i = 0; i < 6; i++) { deep += L"\\level" + std::to_wstring(i); CreateDirectoryW(deep.c_str(), nullptr); } leaf = deep + L"\\" + tag + L"-deep.txt"; write(leaf, "deep");
      std::wstring moved = a + L"\\moved once", again = b + L" moved twice"; MoveFileW((a + L"\\level0").c_str(), moved.c_str()); MoveFileW(moved.c_str(), again.c_str()); std::wstring at = again + leaf.substr(a.size() + 7);
      expect("1500 files and a deep folder", tag + L"-deep", { { at, 4 } }); Sleep(1500); expect("stays after the backlog", tag + L"-deep", { { at, 4 } });
      DeleteFileW(at.c_str()); for (int i = 5; i > 0; i--) { std::wstring d = again; for (int k = 1; k <= i; k++) d += L"\\level" + std::to_wstring(k); RemoveDirectoryW(d.c_str()); } RemoveDirectoryW(again.c_str()); for (int i = 0; i < 1500; i++) DeleteFileW((a + L"\\" + std::to_wstring(i) + L".bulk").c_str()); expect("bulk delete", tag + L"-deep", {}); }
    // 占用着的文件被删除：名字立刻消失，文件本体等占用结束才没
    { std::wstring held = a + L"\\" + tag + L"-held.dll"; write(held, "x"); expect("held file", tag + L"-held", { { held, 1 } }); HANDLE h = CreateFileW(held.c_str(), GENERIC_READ, 7, nullptr, OPEN_EXISTING, 0, nullptr); DeleteFileW(held.c_str()); expect("delete while in use", tag + L"-held", {}); CloseHandle(h); Sleep(500); expect("after it is released", tag + L"-held", {}); }
    for (int i = 0; i < 700; i++) write(a + L"\\" + tag + L"-many-" + std::to_wstring(i) + L".log", "x");
    { auto t = GetTickCount64(); PaneIndexPage p{}; do { std::wstring q = tag + L"-many-"; PaneIndexRequest r{ q.c_str(), nullptr, 0, 0, 0, 50, nullptr }; PaneIndexQuery(&r, &p, nullptr, nullptr, 0); if (p.total == 700) break; Sleep(20); } while (since(t) < 10); printf("  %-28s %s total=%d after %llu ms\n", "700 files at once", p.total == 700 ? "ok" : "WRONG", p.total, GetTickCount64() - t); if (p.total != 700) failures++; }
    PaneIndexStop(); std::wstring late = a + L"\\" + tag + L"-late.md"; write(late, "late"); DeleteFileW((a + L"\\" + tag + L"-many-5.log").c_str());
    PaneIndexStart(dir, kinds_, L"", 4); ready(60); expect("changes while stopped", tag + L"-late", { { late, 4 } }, 150);      // 上次没核对完就退出的话要重新列一遍全盘 { std::wstring q = tag + L"-many-"; PaneIndexRequest r{ q.c_str(), nullptr, 0, 0, 0, 50, nullptr }; PaneIndexPage p; auto t = GetTickCount64(); do { PaneIndexQuery(&r, &p, nullptr, nullptr, 0); Sleep(20); } while (p.total != 699 && since(t) < 30); printf("  deletion while stopped       %s after %llu ms\n", p.total == 699 ? "ok" : "WRONG", GetTickCount64() - t); if (p.total != 699) failures++; }
    for (int i = 0; i < 700; i++) DeleteFileW((a + L"\\" + tag + L"-many-" + std::to_wstring(i) + L".log").c_str()); DeleteFileW(late.c_str()); RemoveDirectoryW(a.c_str()); RemoveDirectoryW(c.c_str()); RemoveDirectoryW(root.c_str()); expect("delete everything", tag, {});
    // 重建期间也要跟得上：从开始列目录一直试到新索引换上去
    { auto& v = *state->volumes[0]; PaneIndexRebuild(); auto t = GetTickCount64(); int rounds = 0; ULONGLONG worst = 0;
      CreateDirectoryW(root.c_str(), nullptr); expect("folder during rebuild", tag, { { root, -1 } });
      while ((v.walking || since(t) < 5) && since(t) < 200) { std::wstring p = root + L"\\" + tag + L"-r" + std::to_wstring(rounds++) + L".txt", q = p.substr(root.size() + 1); auto one = GetTickCount64(); write(p, "x"); while (paths(q).count(p) == 0 && since(one) < 10) Sleep(20); worst = std::max(worst, GetTickCount64() - one); if (since(one) >= 10) failures++; Sleep(1500); }
      printf("  during rebuild (%.0f s): %d files, slowest visible after %llu ms\n", since(t), rounds, worst);
      std::wstring q = tag + L"-r"; PaneIndexRequest r{ q.c_str(), nullptr, 0, 0, 0, 50, nullptr }; PaneIndexPage p; PaneIndexQuery(&r, &p, nullptr, nullptr, 0); printf("  after rebuild: %d of %d\n", p.total, rounds); if (p.total != rounds) failures++;
      for (int i = 0; i < rounds; i++) DeleteFileW((root + L"\\" + tag + L"-r" + std::to_wstring(i) + L".txt").c_str()); RemoveDirectoryW(root.c_str()); expect("delete after rebuild", tag, {}); }
    // 没核对完就退出：不能留下「已经同步」的断点
    { auto saved = [&] { WIN32_FIND_DATAW f{}; HANDLE h = FindFirstFileW((std::wstring(dir) + L"\\*.state").c_str(), &f); if (h != INVALID_HANDLE_VALUE) FindClose(h); return h != INVALID_HANDLE_VALUE; };
      PaneIndexRebuild(); Sleep(3000); state->volumes[0]->lost = true; PaneIndexStop(); CHECK(!saved(), "checkpoint after an unfinished check"); PaneIndexStart(dir, kinds_, L"", 4); ready(200); Sleep(500); PaneIndexStop(); CHECK(saved(), "no checkpoint after a clean stop"); printf("  checkpoint rules             %s\n", saved() ? "ok" : "WRONG"); }
    printf("live failures=%d\n", failures); return failures != 0;
}

// 不停地查、不停地改，中间重建几次；私有内存和句柄要稳住
int soak(const wchar_t* dir, const std::wstring& where, double seconds) {
    if (PaneIndexStart(dir, kinds_, L"", 4) != 1 || !ready(200)) { PaneIndexStop(); return 1; }
    std::mt19937_64 rng(3); std::vector<PaneIndexRow> rows(50); std::vector<wchar_t> text(1 << 18); auto t = GetTickCount64(); double next = 0; u64 queries = 0; int step = 0; std::wstring root = where + L"\\soak"; CreateDirectoryW(root.c_str(), nullptr);
    static const wchar_t* fixed[] = { L"as", L"report", L"*.pdf", L"src main", L"node_modules\\a", L"ext:dll sys", L"图片", L"!a b", L"index.js", L"e" };
    while (since(t) < seconds) {
        for (int i = 0; i < 200; i++) { std::wstring q; if (i % 50 == 0) q = fixed[rng() % std::size(fixed)]; else for (u64 n = 1 + rng() % 5; n; n--) q += static_cast<wchar_t>(L'a' + rng() % 26); PaneIndexRequest r{ q.c_str(), nullptr, static_cast<int>(rng() % 4 ? 0 : rng() % 12), static_cast<int>(rng() % 5 == 0), static_cast<int>(rng() % 20 ? 0 : 100), 50, nullptr }; PaneIndexPage p; int ok = PaneIndexQuery(&r, &p, rows.data(), text.data(), static_cast<unsigned>(text.size())); CHECK(ok == 1 || ok == 2, "query %d", ok); queries++; }
        std::wstring p = root + L"\\soak-" + std::to_wstring(step % 400) + L".txt"; HANDLE h = CreateFileW(p.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr); DWORD n; WriteFile(h, "x", 1 + step % 2 * 0, &n, nullptr); CloseHandle(h); if (step % 3 == 0) DeleteFileW((root + L"\\soak-" + std::to_wstring((step + 200) % 400) + L".txt").c_str()); step++;
        if (since(t) >= next) { DWORD handles = 0; GetProcessHandleCount(GetCurrentProcess(), &handles); PROCESS_MEMORY_COUNTERS_EX m{}; GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&m), sizeof m); PaneIndexStatus s{}; PaneIndexGetStatus(&s); FILETIME c, e, k, u; GetProcessTimes(GetCurrentProcess(), &c, &e, &k, &u); auto& v = *state->volumes[0]; printf("  %4.0f s: private=%.1f MB handles=%lu queries=%llu updates=%lld generation=%llu cpu=%.0f s\n", since(t), m.PrivateUsage / 1e6, handles, queries, s.updates, v.generation, ((static_cast<u64>(k.dwHighDateTime) << 32 | k.dwLowDateTime) + (static_cast<u64>(u.dwHighDateTime) << 32 | u.dwLowDateTime)) / 1e7); if (static_cast<int>(next) % 60 == 30) PaneIndexRebuild(); next += 15; }
        Sleep(20);
    }
    for (int i = 0; i < 400; i++) DeleteFileW((root + L"\\soak-" + std::to_wstring(i) + L".txt").c_str()); RemoveDirectoryW(root.c_str()); PaneIndexStop();
    PROCESS_MEMORY_COUNTERS_EX m{}; GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&m), sizeof m); DWORD handles = 0; GetProcessHandleCount(GetCurrentProcess(), &handles); printf("  stopped: private=%.1f MB handles=%lu failures=%d\n", m.PrivateUsage / 1e6, handles, failures); return failures != 0;
}

// 小索引反复建、改、合并、修补、保存、恢复：每条分配路径都走几百遍，内存和句柄不能涨
// 堆里真正占用的字节和块数，堆以外的私有内存。私有内存总数含堆的空闲碎片，涨了不等于泄漏；这三个数涨了才是
struct Memory { size_t used = 0, count = 0, outside = 0; };
static Memory measure() {
    Memory m; HANDLE heaps[64]; DWORD n = std::min<DWORD>(GetProcessHeaps(64, heaps), 64); std::vector<std::pair<const BYTE*, const BYTE*>> own; own.reserve(4096); size_t total = 0;
    for (DWORD i = 0; i < n; i++) { HeapLock(heaps[i]); PROCESS_HEAP_ENTRY e{}; while (HeapWalk(heaps[i], &e)) { if (e.wFlags & PROCESS_HEAP_ENTRY_BUSY) { m.used += e.cbData; m.count++; } if (e.wFlags & PROCESS_HEAP_REGION) { if (own.size() < own.capacity()) own.push_back({ static_cast<const BYTE*>(e.Region.lpFirstBlock), static_cast<const BYTE*>(e.Region.lpLastBlock) }); } } HeapUnlock(heaps[i]); }
    std::vector<const void*> bases; bases.reserve(own.size() + n); for (auto& o : own) { MEMORY_BASIC_INFORMATION b{}; if (VirtualQuery(o.first, &b, sizeof b)) bases.push_back(b.AllocationBase); } for (DWORD i = 0; i < n; i++) { MEMORY_BASIC_INFORMATION b{}; if (VirtualQuery(heaps[i], &b, sizeof b)) bases.push_back(b.AllocationBase); }
    MEMORY_BASIC_INFORMATION b{}; for (const BYTE* p = nullptr; VirtualQuery(p, &b, sizeof b); p = static_cast<const BYTE*>(b.BaseAddress) + b.RegionSize) if (b.State == MEM_COMMIT && b.Type == MEM_PRIVATE && std::find(bases.begin(), bases.end(), b.AllocationBase) == bases.end()) total += b.RegionSize;
    m.outside = total; return m;
}
int leak(double seconds) {
    wchar_t temp[MAX_PATH]; GetTempPathW(MAX_PATH, temp); std::wstring dir = std::wstring(temp) + L"pane-index-leak-" + std::to_wstring(GetCurrentProcessId()); CreateDirectoryW(dir.c_str(), nullptr);
    auto usage = [] { PROCESS_MEMORY_COUNTERS_EX m{}; GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&m), sizeof m); DWORD h = 0; GetProcessHandleCount(GetCurrentProcess(), &h); return std::pair<double, DWORD>(m.PrivateUsage / 1e6, h); };
    auto t = GetTickCount64(); int cycle = 0; double early = 0, next = 0; DWORD handles = 0; Memory first;
    while (since(t) < seconds) {
        { Model m(cycle, dir); m.base(2000); for (int i = 0; i < 900; i++) { if (i % 3 == 0) m.add(false); else { size_t at = m.pick(m.rows.size()); if (m.rows[at].kind != FolderCategory) i % 3 == 1 ? m.touch(at) : m.remove(at); } }
          m.v.patch(m.v.base); m.v.patch(m.v.added.big); m.checks(3); m.v.flush(m.v.added, false, true); m.checks(3); m.v.journal = true; m.v.save(); USN_JOURNAL_DATA_V0 j{};
          { Volume w(L"C:", dir, m.kinds, 4); w.rootId = 5; w.serial = 0x1234; w.journal = true; w.rootFolded = "c:\\"; m.v.reset(nullptr); bool ok = w.load(j); CHECK(ok && w.base, "load"); std::swap(m.v.base, w.base); std::swap(m.v.added, w.added); std::swap(m.v.baseGraves, w.baseGraves); }
          m.checks(6); m.v.generation = std::max(m.v.generation, 1ull); m.v.compact(); m.places(); m.checks(3); std::wstring made = m.v.base->storage.path; m.v.reset(nullptr); DeleteFileW(made.c_str()); }
        cycle++; if (cycle == 40) { auto u = usage(); early = u.first; handles = u.second; first = measure(); }
        if (since(t) >= next) { auto u = usage(); auto m = measure(); printf("  %3.0f s cycle %d: private=%.2f MB handles=%lu blocks=%lld | heap used=%.1f KB in %zu, outside heaps=%.1f KB\n", since(t), cycle, u.first, u.second, blocks(), m.used / 1e3, m.count, m.outside / 1e3); next += seconds / 6; }
    }
    auto u = usage(); auto last = measure(); printf("leak: %d cycles, private %.2f -> %.2f MB, handles %lu -> %lu, heap used %.1f -> %.1f KB in %zu -> %zu blocks, outside heaps %.1f -> %.1f KB, failures=%d\n", cycle, early, u.first, handles, u.second, first.used / 1e3, last.used / 1e3, first.count, last.count, first.outside / 1e3, last.outside / 1e3, failures);
    WIN32_FIND_DATAW f{}; HANDLE h = FindFirstFileW((dir + L"\\*").c_str(), &f); do DeleteFileW((dir + L"\\" + f.cFileName).c_str()); while (FindNextFileW(h, &f)); FindClose(h); RemoveDirectoryW(dir.c_str()); return failures != 0 || cycle < 40 || last.used > first.used + 64000 || last.count > first.count + 64 || last.outside > first.outside + 512000 || u.first > early + 32 || u.second > handles + 4;
}
// 两次整体合并之间内存最多涨到多少：拿真实索引里的名字，一直改到触发合并为止（七成改动落在最近改过的文件上）
int limit(const wchar_t* dir) {
    std::wstring source; { WIN32_FIND_DATAW f{}; HANDLE h = FindFirstFileW((std::wstring(dir) + L"\\*.idx").c_str(), &f); if (h == INVALID_HANDLE_VALUE) return 1; source = std::wstring(dir) + L"\\" + f.cFileName; FindClose(h); }
    Segment from; if (!from.open(source)) return 1; Kinds kinds; kinds.parse(kinds_); Volume v(L"C:", dir, kinds, 4); v.rootId = 5; v.serial = 0x11317; v.rootFolded = "c:\\"; u32 n = from.count(); std::vector<wchar_t> name(1024);
    auto put = [&](Docs& docs, u32 d, i64 time) { size_t m = unfold(from.name(d), from.length(d), from.bits, from.start[d], name.data()); u32 p = from.parent[d]; docs.add(name.data(), m, d + 100ull, p == None ? 5 : p + 100ull, from.size[d], time, from.kind[d], from.place[d]); };
    { Docs docs; docs.reserve(n, static_cast<size_t>(from.header.textBytes)); for (u32 d = 0; d < n; d++) put(docs, d, from.time[d]); v.install(v.makeBase(docs, 0)); }
    std::vector<u32> hot(n); for (u32 i = 0; i < n; i++) hot[i] = i; std::sort(hot.begin(), hot.end(), [&](u32 a, u32 b) { return from.time[a] > from.time[b]; });
    std::mt19937_64 rng(5); u32 most = v.mergeLimit(), changes = 0, step = 0; auto t = GetTickCount64(); double peak = 0; LARGE_INTEGER hz; QueryPerformanceFrequency(&hz);
    auto report = [&](const char* what) {
        auto m = measure(); peak = std::max(peak, (m.used + m.outside) / 1e6); size_t lists = 0, ids = 0; for (const Segment* s : { v.base.get(), v.added.big.get() }) if (s) { lists += s->patches.size(); for (auto& p : s->patches) ids += p.second.size(); }
        v.usedAt = GetTickCount64(); v.settle();      // 打开搜索窗口时就是这样：先把零散的改动合并好
        std::vector<Query> qs; while (qs.size() < 1500) { u32 d = static_cast<u32>(rng() % n), len = 2 + static_cast<u32>(qs.size() % 5); if (from.length(d) < len) continue; u32 at = static_cast<u32>(rng() % (from.length(d) - len + 1)); std::wstring w; bool ok = true; for (u32 k = 0; k < len; k++) { char ch = from.name(d)[at + k]; ok &= ch > 32; w += static_cast<wchar_t>(ch); } Query q; if (!ok || !parsePlain(w.c_str(), q)) continue; q.need = 50; qs.push_back(q); }
        std::vector<double> us; double sum = 0; static Hits hits; std::vector<Hit> slow; for (int pass = 0; pass < 6; pass++) for (size_t i = 0; i < qs.size(); i++) { u32 counts[Categories]{}; LARGE_INTEGER a, b; QueryPerformanceCounter(&a); v.search(qs[i], counts, hits, slow, false); QueryPerformanceCounter(&b); double x = (b.QuadPart - a.QuadPart) * 1e6 / hz.QuadPart; if (!pass) us.push_back(x); else us[i] = std::min(us[i], x); } for (double x : us) sum += x;
        std::sort(us.begin(), us.end()); PROCESS_MEMORY_COUNTERS_EX c{}; GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&c), sizeof c);
        printf("  %-14s changes=%u dead=%u recent=%u | in use %.1f MB, private %.1f MB, patched lists %zu (%.1f MB) | query avg=%.1f p50=%.1f p99=%.1f us | %.0f s\n", what, changes, v.base->deadCount, (v.added.big ? v.added.big->count() : 0) + (v.added.small ? v.added.small->count() : 0), (m.used + m.outside) / 1e6, c.PrivateUsage / 1e6, lists, ids * 4 / 1e6, sum / us.size(), us[us.size() / 2], us[us.size() * 99 / 100], since(t)); fflush(stdout);
    };
    v.usedAt = GetTickCount64(); report("start");
    while (v.base->deadCount <= most && (v.added.big ? v.added.big->count() : 0) + (v.added.small ? v.added.small->count() : 0) <= most) {
        u32 d = rng() % 10 < 7 ? hot[rng() % (n / 3)] : static_cast<u32>(rng() % n); std::vector<Ref> have; v.lookup(d + 100ull, [&](Ref x) { have.push_back(x); }); for (Ref x : have) v.kill(x);
        put(v.added.fresh, d, now()); v.added.gone.push_back(0); v.settle(); changes++;
        if (changes / 12500 != step) { step = changes / 12500; v.patch(v.base); v.patch(v.added.big); if (step <= 2 || step % 2 == 0) report("changing"); }
    }
    v.patch(v.base); v.patch(v.added.big); report("at the limit"); v.compact(); report("after merge");
    printf("limit: %u files, merge after %u changes, most in use %.1f MB\n", n, changes, peak); std::wstring made = v.base->storage.path; v.reset(nullptr); DeleteFileW(made.c_str()); return peak > 64;
}
// 没人搜索时提前合并：先不触发，改短等待时间后触发；合并前后都搜得到，途中查询不失败
int quiet(const wchar_t* dir, const std::wstring& where) {
    if (PaneIndexStart(dir, kinds_, L"C:", 4) != 1 || !ready(250)) { PaneIndexStop(); return 1; } Volume& v = *state->volumes[0]; while (v.walking || v.lost) Sleep(200);
    std::wstring tag = L"panequiet" + std::to_wstring(GetTickCount64()), root = where + L"\\" + tag; CreateDirectoryW(root.c_str(), nullptr); constexpr int many = static_cast<int>(IdleMerge) + 300;
    auto total = [&] { static Hits hits; static std::vector<Hit> slow; Query q; parsePlain((tag + L"-").c_str(), q); q.need = 50; u32 counts[Categories]{}; AcquireSRWLockShared(&v.lock); v.search(q, counts, hits, slow, false); ReleaseSRWLockShared(&v.lock); int n = 0; for (u32 c : counts) n += static_cast<int>(c); return n; };      // 不经过 PaneIndexQuery，免得算作有人在搜索
    for (int i = 0; i < many; i++) CloseHandle(CreateFileW((root + L"\\" + tag + L"-" + std::to_wstring(i) + L".txt").c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr));
    auto t = GetTickCount64(); while (total() != many && since(t) < 60) Sleep(100); CHECK(total() == many, "before merge %d", total()); u64 generation = v.generation; Sleep(12000); CHECK(v.generation == generation, "merged too early");
    quietTime = 1000; mergeGap = 0; t = GetTickCount64(); int wrong = 0, asked = 0; while (v.generation == generation && since(t) < 120) { asked++; if (total() != many) wrong++; Sleep(20); } CHECK(v.generation > generation, "no merge"); CHECK(!wrong, "%d of %d wrong during merge", wrong, asked);
    quietTime = 600000; mergeGap = 72000000000; for (int i = 0; i < 100; i++) { if (total() != many) wrong++; Sleep(10); } CHECK(!wrong, "after merge %d", total()); CHECK(!v.added.big || v.added.big->count() < IdleMerge, "still %u apart", v.added.big->count()); printf("  merged after %.1f s, %d queries meanwhile, %d wrong\n", since(t), asked, wrong);
    for (int i = 0; i < many; i++) DeleteFileW((root + L"\\" + tag + L"-" + std::to_wstring(i) + L".txt").c_str()); RemoveDirectoryW(root.c_str()); t = GetTickCount64(); while (total() && since(t) < 60) Sleep(100); CHECK(!total(), "left %d", total());
    PaneIndexStop(); printf("quiet failures=%d\n", failures); return failures != 0;
}
// 磁盘满时：查询照常、改动照样搜得到、维护线程还活着；恢复后自动合并
int faults(const wchar_t* dir, const std::wstring& where) {
    if (PaneIndexStart(dir, kinds_, L"C:", 4) != 1 || !ready(250)) { PaneIndexStop(); return 1; } Volume& v = *state->volumes[0]; while (v.walking || v.lost) Sleep(200); retryUnit = 300;
    std::wstring tag = L"panefault" + std::to_wstring(GetTickCount64()), root = where + L"\\" + tag; CreateDirectoryW(root.c_str(), nullptr);
    auto total = [&](const std::wstring& q) { PaneIndexRequest r{ q.c_str(), nullptr, 0, 0, 0, 50, nullptr }; PaneIndexPage p; int ok = PaneIndexQuery(&r, &p, nullptr, nullptr, 0); CHECK(ok == 1, "query %d", ok); return p.total; };
    auto until = [&](const char* what, auto&& f, double limit = 40) { auto t = GetTickCount64(); while (!f() && since(t) < limit) Sleep(50); bool ok = f(); printf("  %-36s %s after %llu ms\n", what, ok ? "ok" : "WRONG", GetTickCount64() - t); if (!ok) failures++; };
    auto fill = [&](int from, int to) { for (int i = from; i < to; i++) CloseHandle(CreateFileW((root + L"\\" + tag + L"-" + std::to_wstring(i) + L".txt").c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr)); };
    int before = total(L"index.js"); failStorage = true; fill(0, 900); until("900 new files while merging fails", [&] { return total(tag + L"-") == 900; }); CHECK(v.added.fresh.count() >= 900 || v.settleAt, "merge did not fail");
    u64 generation = v.generation; PaneIndexRebuild(); until("rebuild fails, old index stays", [&] { return v.mergeAt != 0 && !v.walking; }, 200); CHECK(v.phase == 2 && std::abs(total(L"index.js") - before) < 200, "old index gone, phase %d", v.phase.load());
    fill(900, 1000); until("changes still tracked", [&] { return total(tag + L"-") == 1000; });
    failStorage = false; until("merges again after recovery", [&] { return v.added.fresh.count() < 900; }); until("rebuilds after recovery", [&] { return !v.lost && !v.walking; }, 200); while (v.walking) Sleep(200); CHECK(total(tag + L"-") == 1000, "total %d", total(tag + L"-")); printf("  generation %llu -> %llu\n", generation, v.generation);
    for (int i = 0; i < 1000; i++) DeleteFileW((root + L"\\" + tag + L"-" + std::to_wstring(i) + L".txt").c_str()); RemoveDirectoryW(root.c_str()); until("cleanup", [&] { return total(tag) == 0; }); retryUnit = 60000; PaneIndexStop();
    int left = 0; WIN32_FIND_DATAW f{}; HANDLE h = FindFirstFileW((std::wstring(dir) + L"\\*.idx").c_str(), &f); if (h != INVALID_HANDLE_VALUE) { do left++; while (FindNextFileW(h, &f)); FindClose(h); } CHECK(left == 1, "index files left: %d", left); printf("faults failures=%d\n", failures); return failures != 0;
}
// 反复启动，在随机时刻停止（列目录、合并、补积压、修补名单的途中都会碰到）；另一个线程一直在查
int stopstart(const wchar_t* dir, const std::wstring& where, double seconds) {
    std::mt19937_64 rng(GetTickCount64()); auto t = GetTickCount64(); int cycles = 0; ULONGLONG worst = 0; std::atomic<bool> end{ false }; std::atomic<int> bad{ 0 }; std::wstring root = where + L"\\stopstart"; CreateDirectoryW(root.c_str(), nullptr);
    std::thread asker([&] { static const wchar_t* q[] = { L"as", L"*.dll sys", L"index.js", L"e", L"users\\t", L"stopstart-" }; std::vector<PaneIndexRow> rows(50); std::vector<wchar_t> text(1 << 17); for (int i = 0; !end; i++) { PaneIndexRequest r{ q[i % 6], nullptr, 0, i % 5 == 0, 0, 50, nullptr }; PaneIndexPage p; int ok = PaneIndexQuery(&r, &p, rows.data(), text.data(), 1 << 17); if (ok < 0) bad++; Sleep(5); } });
    while (since(t) < seconds) {
        PaneIndexStart(dir, kinds_, L"C:", 4); int kind = static_cast<int>(rng() % 4); if (kind == 0) { ready(100); PaneIndexRebuild(); }
        for (int i = 0; i < 400; i++) CloseHandle(CreateFileW((root + L"\\stopstart-" + std::to_wstring(rng() % 3000) + L".txt").c_str(), GENERIC_WRITE, 0, nullptr, i % 2 ? CREATE_ALWAYS : OPEN_ALWAYS, i % 3 ? 0 : FILE_FLAG_DELETE_ON_CLOSE, nullptr));
        if (kind == 1) PaneIndexWarm(); Sleep(static_cast<DWORD>(rng() % (kind == 2 ? 200 : 9000))); bool walking = state->volumes[0]->walking, first = !state->volumes[0]->base, helping = state->volumes[0]->helping; size_t waiting = state->volumes[0]->backlog.size(); auto s = GetTickCount64(); PaneIndexStop(); auto took = GetTickCount64() - s; if (took > 800) printf("  slow stop %llu ms: kind=%d walking=%d first=%d patching=%d backlog=%zu\n", took, kind, walking, first, helping, waiting); worst = std::max(worst, took); cycles++;
    }
    end = true; asker.join(); for (int i = 0; i < 3000; i++) DeleteFileW((root + L"\\stopstart-" + std::to_wstring(i) + L".txt").c_str()); RemoveDirectoryW(root.c_str());
    DWORD handles = 0; GetProcessHandleCount(GetCurrentProcess(), &handles); printf("stopstart: %d cycles, slowest stop %llu ms, failed queries %d, handles %lu\n", cycles, worst, bad.load(), handles); return bad != 0;
}
// 打印每个查询的总数，用来和 dir 的结果核对
int ask(const wchar_t* dir, int count, wchar_t** queries) {
    if (PaneIndexStart(dir, kinds_, L"", 4) != 1 || !ready(200)) { PaneIndexStop(); return 1; } PaneIndexWarm(); Sleep(9000);
    for (int i = 0; i < count; i++) { PaneIndexRequest r{ queries[i], nullptr, 0, 0, 0, 1, nullptr }; PaneIndexPage p; PaneIndexQuery(&r, &p, nullptr, nullptr, 0); printf("%d %lld us [%ls]\n", p.total, p.lookupNs / 1000, queries[i]); }
    PaneIndexStop(); return 0;
}
// 列出一个查询的全部路径（UTF-8，每行一个）
int list(const wchar_t* dir, const wchar_t* query, const wchar_t* output) {
    if (PaneIndexStart(dir, kinds_, L"", 4) != 1 || !ready(200)) { PaneIndexStop(); return 1; } PaneIndexWarm(); Sleep(9000);
    std::vector<PaneIndexRow> rows(20000); std::vector<wchar_t> text(8 << 20); PaneIndexRequest r{ query, nullptr, 0, 0, 0, 20000, nullptr }; PaneIndexPage p; int ok = PaneIndexQuery(&r, &p, rows.data(), text.data(), static_cast<unsigned>(text.size())); FILE* f = _wfopen(output, L"wb");
    for (int i = 0; i < p.rows && f; i++) { std::string s; for (int k = 0; k < rows[i].pathLength; k++) encode(s, text[rows[i].path + k]); fprintf(f, "%s\n", s.c_str()); }
    if (f) fclose(f); printf("result %d total %d rows %d\n", ok, p.total, p.rows); PaneIndexStop(); return 0;
}
// 没人搜索时占多少
int idle(const wchar_t* dir, double seconds) {
    if (PaneIndexStart(dir, kinds_, L"", 4) != 1 || !ready(200)) { PaneIndexStop(); return 1; } Sleep(25000);
    auto cpu = [] { FILETIME c, e, k, u; GetProcessTimes(GetCurrentProcess(), &c, &e, &k, &u); return ((static_cast<u64>(k.dwHighDateTime) << 32 | k.dwLowDateTime) + (static_cast<u64>(u.dwHighDateTime) << 32 | u.dwLowDateTime)) / 1e7; };
    PaneIndexStatus a{}, b{}; PaneIndexGetStatus(&a); double from = cpu(); auto t = GetTickCount64(); Sleep(static_cast<DWORD>(seconds * 1000)); PaneIndexGetStatus(&b); printf("idle %.0f s: cpu=%.2f s = %.2f%% of one core, %lld index updates\n", since(t), cpu() - from, (cpu() - from) / since(t) * 100, b.updates - a.updates); memory("idle"); PaneIndexStop(); return 0;
}

// 把真实索引里的名字翻倍到 count 个文件，量查询耗时是否随规模增长
int scale(const wchar_t* dir, u32 count) {
    std::wstring source; { WIN32_FIND_DATAW f{}; HANDLE h = FindFirstFileW((std::wstring(dir) + L"\\*.idx").c_str(), &f); if (h == INVALID_HANDLE_VALUE) return 1; source = std::wstring(dir) + L"\\" + f.cFileName; FindClose(h); }
    Segment from; if (!from.open(source)) return 1; Kinds kinds; kinds.parse(kinds_); Volume v(L"C:", dir, kinds, 4); v.rootId = 5; v.serial = 0x5ca1e; v.rootFolded = "c:\\"; std::vector<std::wstring> texts;
    {   Docs docs; docs.reserve(count, static_cast<size_t>(from.header.textBytes) * (count / from.count() + 1)); std::vector<wchar_t> name(1024);
        for (u32 i = 0; i < count; i++) { u32 d = i % from.count(), copy = i / from.count(); size_t n = unfold(from.name(d), from.length(d), from.bits, from.start[d], name.data()); if (copy) { name[n++] = L'~'; name[n++] = static_cast<wchar_t>(L'0' + copy); } u32 p = from.parent[d]; docs.add(name.data(), n, i + 100ull, p == None ? 5 : p + 100ull, from.size[d], from.time[d], from.kind[d], from.place[d]); }
        auto t = GetTickCount64(); v.install(v.makeBase(docs, 0)); printf("%u files, %u suffixes, built in %.1f s, %.0f MB\n", v.base->count(), v.base->header.suffixes, since(t), v.base->storage.bytes() / 1e6); }
    std::mt19937_64 rng(11); LARGE_INTEGER hz; QueryPerformanceFrequency(&hz); double all = 0; int groups = 0; SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);
    for (u32 len : { 1u, 2u, 3u, 4u, 8u, 0u }) {
        std::vector<Query> qs; while (qs.size() < 2000) { u32 d = static_cast<u32>(rng() % from.count()), n = from.length(d), want = len ? len : n; if (n < want) continue; u32 at = static_cast<u32>(rng() % (n - want + 1)); std::wstring w; bool ok = true; for (u32 i = 0; i < want; i++) { char c = from.name(d)[at + i]; ok &= c > 32; w += static_cast<wchar_t>(c); } Query q; if (!ok || !parsePlain(w.c_str(), q)) continue; q.need = 50; qs.push_back(q); }
        static Hits hits; std::vector<Hit> slow; std::vector<double> us;
        for (int pass = 0; pass < 3; pass++) { us.clear(); for (auto& q : qs) { u32 counts[Categories]{}; LARGE_INTEGER a, b; QueryPerformanceCounter(&a); v.search(q, counts, hits, slow, false); QueryPerformanceCounter(&b); us.push_back((b.QuadPart - a.QuadPart) * 1e6 / hz.QuadPart); } }
        std::sort(us.begin(), us.end()); double sum = 0; for (double x : us) sum += x; printf("  %s%u: avg=%.2f p50=%.2f p99=%.2f us\n", len ? "chars " : "full name ", len, sum / us.size(), us[us.size() / 2], us[us.size() * 99 / 100]); all += sum / us.size(); groups++;
    }
    { std::string text(v.base->text, v.base->header.textBytes); for (const char* q : { "as", "report" }) { double least = 1e9; size_t n = 0; for (int k = 0; k < 5; k++) { LARGE_INTEGER a, b; n = 0; QueryPerformanceCounter(&a); scanText(text.data(), text.size(), q, strlen(q), [&](size_t at) { n++; return at + 1; }); QueryPerformanceCounter(&b); least = std::min(least, (b.QuadPart - a.QuadPart) * 1e3 / hz.QuadPart); } printf("  full scan '%s' %zu hits %.2f ms\n", q, n, least); } }
    printf("  average %.2f us; 40 ms / average = %.0f\n", all / groups, 40000 / (all / groups)); std::wstring made = v.base->storage.path; v.reset(nullptr); DeleteFileW(made.c_str()); return 0;
}

// 索引和磁盘是否一致：跟着真实改动跑 minutes 分钟，再用另一套接口（FindFirstFileEx）独立遍历全盘逐条比对。
// 遍历期间磁盘还在变，所以有出入的隔一会儿再核对一次，两次都不对才算错。
int audit(const wchar_t* dir, double minutes, int rounds) {
    if (PaneIndexStart(dir, kinds_, L"C:", 4) != 1 || !ready(280)) { PaneIndexStop(); return 1; }
    Volume& v = *state->volumes[0]; int wrong = 0;
    auto hashOf = [](const wchar_t* s, size_t n) { static thread_local std::wstring low; low.assign(s, n); CharLowerBuffW(low.data(), static_cast<DWORD>(n)); u64 h = 1469598103934665603ull; for (wchar_t c : low) h = (h ^ c) * 1099511628211ull; return mix(h); };
    // 索引里每个条目的完整路径；want 不为空时只收集这些哈希的路径
    auto snapshot = [&](std::vector<u64>& out, const std::unordered_set<u64>* want, std::vector<std::wstring>* paths) {
        out.clear(); AcquireSRWLockShared(&v.lock); u32 broken = 0;
        auto one = [&](Ref r) { static u32 k = 0; if (!(++k & 1023)) { arena.reset(); } auto [at, n, name] = v.path(Hit{ 0, r.doc, static_cast<u16>(r.part), 0 }); (void)name; if (!n) { broken++; return; } u64 h = hashOf(&arena.text[at], n); if (!want) out.push_back(h); else if (want->count(h)) { out.push_back(h); if (paths) paths->push_back(std::wstring(&arena.text[at], n)); } };
        arena.reset(); for (u32 part = PartBase; part <= PartSmall; part++) if (const Segment* s = v.segment(part)) for (u32 d = 0; d < s->count(); d++) if (!s->isDead(d)) one({ part, d });
        for (u32 d = 0; d < v.added.fresh.count(); d++) if (!v.added.gone[d]) one({ PartFresh, d });
        ReleaseSRWLockShared(&v.lock); std::sort(out.begin(), out.end()); return broken;
    };
    for (int round = 0; round < rounds; round++) {
        PaneIndexStatus a{}, b{}; PaneIndexGetStatus(&a); Sleep(static_cast<DWORD>(minutes * 60000)); while (v.walking) Sleep(500); PaneIndexWarm(); Sleep(12000); PaneIndexGetStatus(&b);
        std::vector<u64> index; u32 broken = snapshot(index, nullptr, nullptr); size_t twice = 0; for (size_t i = 1; i < index.size(); i++) twice += index[i] == index[i - 1];
        std::vector<std::atomic<u8>> seen(index.size()); std::vector<std::wstring> pending{ L"C:\\" }, missing; std::mutex m; std::condition_variable cv; int busy = 0; std::atomic<size_t> walked{ 0 }; auto t = GetTickCount64();
        std::vector<std::thread> pool; for (int k = 0; k < 4; k++) pool.emplace_back([&] {
            SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL); std::vector<std::wstring> more, lost; bool holding = false;
            for (;;) {
                std::wstring d; { std::unique_lock g(m); for (auto& x : more) pending.push_back(std::move(x)); more.clear(); if (holding) busy--; holding = false; cv.notify_all(); cv.wait(g, [&] { return !pending.empty() || !busy; }); if (pending.empty()) { for (auto& x : lost) missing.push_back(std::move(x)); return; } d = std::move(pending.back()); pending.pop_back(); busy++; holding = true; }
                WIN32_FIND_DATAW f{}; HANDLE h = FindFirstFileExW((L"\\\\?\\" + d + L"*").c_str(), FindExInfoBasic, &f, FindExSearchNameMatch, nullptr, FIND_FIRST_EX_LARGE_FETCH); if (h == INVALID_HANDLE_VALUE) continue;
                do { if (!wcscmp(f.cFileName, L".") || !wcscmp(f.cFileName, L"..")) continue; std::wstring p = d + f.cFileName; walked++; u64 x = hashOf(p.data(), p.size()); auto at = std::lower_bound(index.begin(), index.end(), x); if (at != index.end() && *at == x) seen[at - index.begin()] = 1; else lost.push_back(p);
                    if ((f.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) && !(f.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) more.push_back(p + L"\\"); } while (FindNextFileW(h, &f)); FindClose(h);
            } });
        for (auto& x : pool) x.join();
        std::unordered_set<u64> doubt; for (size_t i = 0; i < index.size(); i++) if (!seen[i] && (!i || index[i] != index[i - 1])) doubt.insert(index[i]);
        size_t candidates = doubt.size(), lostCount = missing.size(); PaneIndexWarm(); Sleep(15000);
        auto exists = [](const std::wstring& p) { return GetFileAttributesW((L"\\\\?\\" + p).c_str()) != INVALID_FILE_ATTRIBUTES || (GetLastError() != ERROR_FILE_NOT_FOUND && GetLastError() != ERROR_PATH_NOT_FOUND); };
        std::vector<std::wstring> stale, gaps; { std::vector<u64> still; std::vector<std::wstring> paths; snapshot(still, &doubt, &paths); for (auto& p : paths) if (!exists(p)) stale.push_back(p); }
        { std::unordered_set<u64> want; for (auto& p : missing) want.insert(hashOf(p.data(), p.size())); std::vector<u64> now; snapshot(now, &want, nullptr); for (auto& p : missing) if (!std::binary_search(now.begin(), now.end(), hashOf(p.data(), p.size())) && exists(p)) gaps.push_back(p); }
        // 刚刚才变的给最后一次机会
        PaneIndexWarm(); Sleep(8000); auto recheck = [&](std::vector<std::wstring>& list, bool shouldExist) { std::unordered_set<u64> want; for (auto& p : list) want.insert(hashOf(p.data(), p.size())); std::vector<u64> now; snapshot(now, &want, nullptr); std::vector<std::wstring> bad; for (auto& p : list) { bool in = std::binary_search(now.begin(), now.end(), hashOf(p.data(), p.size())); if (shouldExist ? !in && exists(p) : in && !exists(p)) bad.push_back(p); } list.swap(bad); }; recheck(stale, false); recheck(gaps, true);
        printf("audit %d: index %zu, disk %zu (%.0f s), updates since last %lld, duplicates %zu, no path %u | first pass: %zu only in index, %zu only on disk | wrong: stale %zu, missing %zu\n", round + 1, index.size(), walked.load(), since(t), b.updates - a.updates, twice, broken, candidates, lostCount, stale.size(), gaps.size());
        for (size_t i = 0; i < std::min<size_t>(12, stale.size()); i++) { std::string s; fold(stale[i].data(), stale[i].size(), s); printf("   stale   %s\n", s.c_str()); } for (size_t i = 0; i < std::min<size_t>(12, gaps.size()); i++) { std::string s; fold(gaps[i].data(), gaps[i].size(), s); printf("   missing %s\n", s.c_str()); }
        wrong += static_cast<int>(stale.size() + gaps.size()); DWORD handles = 0; GetProcessHandleCount(GetCurrentProcess(), &handles); memory("   memory"); printf("   handles=%lu lost=%d backlog=%zu generation=%llu\n", handles, v.lost, v.backlog.size(), v.generation);
    }
    PaneIndexStop(); return wrong != 0;
}

int wmain(int argc, wchar_t** argv) {
    setvbuf(stdout, nullptr, _IONBF, 0);
    std::wstring mode = argc > 1 ? argv[1] : L"model";
    if (mode == L"live" && argc > 3) return live(argv[2], argv[3]);
    if (mode == L"soak" && argc > 3) return soak(argv[2], argv[3], argc > 4 ? _wtof(argv[4]) : 170);
    if (mode == L"limit" && argc > 2) return limit(argv[2]);
    if (mode == L"quiet" && argc > 3) return quiet(argv[2], argv[3]);
    if (mode == L"leak") return leak(argc > 2 ? _wtof(argv[2]) : 50);
    if (mode == L"idle" && argc > 2) return idle(argv[2], argc > 3 ? _wtof(argv[3]) : 45);
    if (mode == L"list" && argc > 4) return list(argv[2], argv[3], argv[4]);
    if (mode == L"audit" && argc > 2) return audit(argv[2], argc > 3 ? _wtof(argv[3]) : 1, argc > 4 ? _wtoi(argv[4]) : 1);
    if (mode == L"faults" && argc > 3) return faults(argv[2], argv[3]);
    if (mode == L"stopstart" && argc > 3) return stopstart(argv[2], argv[3], argc > 4 ? _wtof(argv[4]) : 60);
    if (mode == L"ask" && argc > 3) return ask(argv[2], argc - 3, argv + 3);
    if (mode == L"scale" && argc > 2) return scale(argv[2], argc > 3 ? static_cast<u32>(_wtoi(argv[3])) : 3000000);
    if (mode == L"profile" && argc > 2) return profile(argv[2]);
    if (mode == L"bench" && argc > 2) return bench(argv[2], argc > 3 ? argv[3] : L"");
    return model(argc > 2 ? _wcstoui64(argv[2], nullptr, 10) : 1, argc > 3 ? _wtof(argv[3]) : 20);
}
