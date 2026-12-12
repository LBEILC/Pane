#include <windows.h>
#include <climits>
#include <cstdio>
#include <cstring>
#include <initializer_list>
#include "../../src/Pane.Native/quirc/quirc_internal.h"

int main()
{
    SetErrorMode(GetErrorMode() | SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
    quirc_code code{};
    quirc_data data{};
    // 直接注入识别器的候选尺寸，验证提取失败时不会把误检尺寸交给截图端。
    quirc reader{};
    reader.num_grids = 1;
    reader.grids[0].grid_size = 201;
    code.size = 21;
    quirc_extract(&reader, 0, &code);
    if (code.size != 0) {
        std::fputs("Oversized candidate survived extraction\n", stderr);
        return 1;
    }
    code.cell_bitmap[0] = 2;
    for (int size : {INT_MIN, 0, 13, 22, 178, 201, INT_MAX}) {
        code.size = size;
        if (quirc_decode_eci(&code, &data, nullptr) != QUIRC_ERROR_INVALID_GRID_SIZE) {
            std::fprintf(stderr, "Expected invalid grid size: %d\n", size);
            return 1;
        }
    }
    // 用容量以内但步长不合法的尺寸，验证翻转会原样保留位图。
    code.size = 22;
    auto original = code;
    quirc_flip(&code);
    if (std::memcmp(code.cell_bitmap, original.cell_bitmap, sizeof(code.cell_bitmap)) != 0) {
        std::fputs("Invalid grid was transposed\n", stderr);
        return 1;
    }
    // 最大合法网格的右上角应翻到左下角，再翻一次应还原。
    code = {};
    code.size = QUIRC_MAX_GRID_SIZE;
    const int x = code.size - 1;
    const int transposed = x * code.size;
    code.cell_bitmap[x / 8] = 1u << (x % 8);
    original = code;
    quirc_flip(&code);
    if (code.cell_bitmap[transposed / 8] != (1u << (transposed % 8))) {
        std::fputs("Maximum grid was not transposed\n", stderr);
        return 1;
    }
    quirc_flip(&code);
    if (std::memcmp(code.cell_bitmap, original.cell_bitmap, sizeof(code.cell_bitmap)) != 0) {
        std::fputs("Maximum grid did not round trip\n", stderr);
        return 1;
    }
    std::puts("PASS QR grid size, invalid flip and maximum grid transpose");
    return 0;
}
