#pragma once
#include <windows.h>
#include <filesystem>
#include <cstdio>
#include <stdexcept>
#include <string>

class TestTempDirectory {
    using Path = std::filesystem::path;
    std::wstring prefix;
    Path root;

    static DWORD Attributes(const Path& path) {
        DWORD flags = GetFileAttributesW(path.c_str());
        if (flags == INVALID_FILE_ATTRIBUTES)
            throw std::system_error(GetLastError(), std::system_category(), "GetFileAttributesW");
        if (flags & FILE_ATTRIBUTE_REPARSE_POINT)
            throw std::runtime_error("unexpected temporary reparse point");
        return flags;
    }

    static void Remove(const Path& path) {
        auto flags = Attributes(path);
        if (flags & FILE_ATTRIBUTE_DIRECTORY)
            for (const auto& child : std::filesystem::directory_iterator(path)) Remove(child.path());
        if ((flags & FILE_ATTRIBUTE_READONLY) && !SetFileAttributesW(path.c_str(), flags & ~FILE_ATTRIBUTE_READONLY))
            throw std::system_error(GetLastError(), std::system_category(), "SetFileAttributesW");
        std::filesystem::remove(path);
    }

public:
    explicit TestTempDirectory(const wchar_t* name) : prefix(name) {
        auto leaf = prefix + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64());
        root = std::filesystem::temp_directory_path() / leaf;
        if (!std::filesystem::create_directory(root)) throw std::runtime_error("temporary directory already exists");
    }
    TestTempDirectory(const TestTempDirectory&) = delete;
    const Path& path() const { return root; }

    void Clean() {
        if (root.empty()) return;
        auto leaf = root.filename();
        if (leaf.wstring().find(prefix) != 0 || root != std::filesystem::temp_directory_path() / leaf)
            throw std::runtime_error("unsafe temporary directory");
        for (unsigned attempt = 0;; ++attempt) {
            try {
                for (auto dir = root.parent_path();; dir = dir.parent_path()) {
                    Attributes(dir);
                    if (dir == dir.root_path()) break;
                }
                Remove(root);
                root.clear();
                return;
            } catch (const std::system_error&) {
                if (attempt == 12) throw;
                Sleep(200);
            }
        }
    }

    // 正常路径显式 Clean 并报告失败；断言或构造夹具抛异常时仍会进入此处。
    ~TestTempDirectory() {
        try { Clean(); }
        catch (const std::exception& error) { std::fprintf(stderr, "temporary cleanup: %s\n", error.what()); }
    }
};
