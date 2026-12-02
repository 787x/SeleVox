#include "ocr.h"

#ifdef SELEVOX_OCR_WORKER_FIXTURE
#include "../../tests/SeleVox.Tests/OcrWorkerFixtureFaults.h"
#endif

#include <windows.h>
#include <cstdlib>
#include <cstdio>
#include <io.h>
#include <cstring>
#include <atomic>
#include <memory>
#include <string>
#include <thread>
#include <vector>

namespace {
constexpr uint32_t magic = 0x584f5653;
constexpr uint32_t version = 2;
constexpr uint32_t response = 0x80000000;
constexpr uint32_t max_paths = 2 * 32768 * 4;
constexpr uint32_t max_text = 1024 * 1024;
enum Op : uint32_t { hello = 1, load, recognize, cancel, probe };
constexpr ocr_status runtime_error = 100;

struct Header { uint32_t magic, version, op, id, length; };
static_assert(sizeof(Header) == 20 && sizeof(ocr_options) == 32 && sizeof(ocr_image) == 40);

HANDLE input, output;
std::atomic<uint32_t> active{0};

template<bool write>
bool transfer(void *buffer, DWORD length) {
    auto *cursor = static_cast<uint8_t *>(buffer);
    while (length) {
        DWORD count = 0;
        const auto ok = write ? WriteFile(output, cursor, length, &count, nullptr) :
                               ReadFile(input, cursor, length, &count, nullptr);
        if (!ok || !count) return false;
        cursor += count;
        length -= count;
    }
    return true;
}

[[noreturn]] void fail() { std::_Exit(2); }

struct Api {
    decltype(&ocr_probe) probe{};
    decltype(&ocr_create) create{};
    decltype(&ocr_recognize) recognize{};
    decltype(&ocr_cancel) cancel{};
    decltype(&ocr_destroy) destroy{};
    decltype(&ocr_free_text) free_text{};

    bool init() {
        wchar_t path[32768];
        const auto length = GetModuleFileNameW(nullptr, path, ARRAYSIZE(path));
        if (!length || length >= ARRAYSIZE(path)) return false;
        std::wstring module_path(path, length);
        module_path.resize(module_path.find_last_of(L'\\') + 1);
        module_path += L"selevox_ocr.dll";
        const auto module = LoadLibraryExW(module_path.c_str(), nullptr,
            LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!module) return false;
        const auto get_version = reinterpret_cast<decltype(&ocr_abi_version)>(GetProcAddress(module, "ocr_abi_version"));
        if (!get_version || get_version() != OCR_ABI_VERSION) return false;
        probe = reinterpret_cast<decltype(probe)>(GetProcAddress(module, "ocr_probe"));
        create = reinterpret_cast<decltype(create)>(GetProcAddress(module, "ocr_create"));
        recognize = reinterpret_cast<decltype(recognize)>(GetProcAddress(module, "ocr_recognize"));
        cancel = reinterpret_cast<decltype(cancel)>(GetProcAddress(module, "ocr_cancel"));
        destroy = reinterpret_cast<decltype(destroy)>(GetProcAddress(module, "ocr_destroy"));
        free_text = reinterpret_cast<decltype(free_text)>(GetProcAddress(module, "ocr_free_text"));
        return probe && create && recognize && cancel && destroy && free_text;
    }
};

void reply(Header request, ocr_status status, char *text = nullptr) {
    const auto bytes = status == OCR_OK && text ? std::strlen(text) : 0;
    if (bytes > max_text) fail();
    Header h{magic, version, request.op | response, request.id, uint32_t(sizeof(status) + bytes)};
    active.store(0); // No further model-handle calls. The reader joins before reusing the handle.
#ifdef SELEVOX_OCR_WORKER_FIXTURE
    if (status == fixture_partial_header) {
        transfer<true>(&h, sizeof(h) / 2);
        std::abort();
    }
    if (status == fixture_partial_body) {
        transfer<true>(&h, sizeof(h));
        transfer<true>(&status, sizeof(status) / 2);
        std::abort();
    }
    if (status == fixture_disconnect) fail();
    if (status == fixture_bad_version || status == fixture_bad_id) {
        if (status == fixture_bad_version) ++h.version;
        else ++h.id;
        status = OCR_OK;
    }
#endif
    if (!transfer<true>(&h, sizeof(h)) || !transfer<true>(&status, sizeof(status)) ||
        !transfer<true>(text, DWORD(bytes))) fail();
}

void isolate_output() {
    input = GetStdHandle(STD_INPUT_HANDLE);
    const auto stdout_handle = GetStdHandle(STD_OUTPUT_HANDLE);
    const auto self = GetCurrentProcess();
    if (!DuplicateHandle(self, stdout_handle, self, &output, 0, FALSE, DUPLICATE_SAME_ACCESS)) fail();
    FILE *file = nullptr;
    if (freopen_s(&file, "NUL", "w", stdout) || freopen_s(&file, "NUL", "w", stderr)) fail();
    if (!SetStdHandle(STD_OUTPUT_HANDLE, reinterpret_cast<HANDLE>(_get_osfhandle(_fileno(stdout)))) ||
        !SetStdHandle(STD_ERROR_HANDLE, reinterpret_cast<HANDLE>(_get_osfhandle(_fileno(stderr))))) fail();
}

bool read_header(Header &h) {
    DWORD count = 0;
    if (!ReadFile(input, &h, sizeof(h), &count, nullptr)) {
        if (count || GetLastError() != ERROR_BROKEN_PIPE) fail();
        return false;
    }
    if (!count) return false;
    if (!transfer<false>(reinterpret_cast<uint8_t *>(&h) + count, sizeof(h) - count) ||
        h.magic != magic || h.version != version || !h.id) fail();
    return true;
}
} // namespace

int main() {
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    _set_abort_behavior(0, _WRITE_ABORT_MSG | _CALL_REPORTFAULT);
    isolate_output();

    Header h{};
    if (!read_header(h)) return 0;
    if (h.op != hello || h.length) fail();
    auto last_id = h.id;
    Api api;
    const auto ready = api.init();
    reply(h, ready ? OCR_OK : runtime_error);
    if (!ready) return 1;

    std::thread work;
    ocr_handle model = 0;
    bool recognizing = false;
    while (read_header(h)) {
        if (h.op == cancel) {
            if (h.length || h.id != last_id) fail();
            // The ABI ignores idle cancel. Keep trying across the entry boundary.
            // Only the reader starts new operations, so this cannot cancel a later one.
            while (active.load() == h.id) {
                if (recognizing) api.cancel(model);
                Sleep(10);
            }
            continue;
        }

        if (h.id <= last_id || active.load()) fail();
        if (work.joinable()) work.join();
        last_id = h.id;
        recognizing = h.op == recognize;
        if ((h.op == load || h.op == probe) && !model && h.length >= 3 && h.length <= max_paths) {
            std::string paths(h.length, '\0');
            if (!transfer<false>(paths.data(), h.length)) fail();
            const auto sep = paths.find('\0');
            if (!sep || sep >= paths.size() - 1 || paths.find('\0', sep + 1) != std::string::npos) fail();
            active.store(h.id);
            work = std::thread([&, h, sep, paths = std::move(paths)] {
                ocr_options options{sizeof(ocr_options), OCR_ABI_VERSION, paths.c_str(), paths.c_str() + sep + 1, 0, 0};
                if (h.op == probe) {
                    reply(h, api.probe(&options));
                    return;
                }
                ocr_handle created = 0;
                const auto status = api.create(&options, &created);
                model = created;
                reply(h, status);
            });
        } else if (h.op == recognize && model && h.length >= 12 && h.length <= 12 + OCR_MAX_PIXELS * 3) {
            uint32_t image_header[3];
            if (!transfer<false>(image_header, sizeof(image_header))) fail();
            const auto width = image_header[0], height = image_header[1], stride = image_header[2];
            const auto pixels = uint64_t(width) * height;
            if (!width || !height || width > OCR_MAX_SIDE || height > OCR_MAX_SIDE || pixels > OCR_MAX_PIXELS ||
                stride != width * 3 || h.length != sizeof(image_header) + pixels * 3) fail();
            std::vector<uint8_t> rgb(size_t(pixels * 3));
            if (!transfer<false>(rgb.data(), DWORD(rgb.size()))) fail();
            active.store(h.id);
            work = std::thread([&, h, width, height, stride, rgb = std::move(rgb)] {
                ocr_image image{sizeof(ocr_image), OCR_ABI_VERSION, rgb.data(), rgb.size(), width, height, stride};
                char *text = nullptr;
                const auto status = api.recognize(model, &image, &text);
                const std::unique_ptr<char, decltype(api.free_text)> owned(text, api.free_text);
                reply(h, status, text);
            });
        } else {
            fail();
        }
    }
    if (active.load()) fail();
    if (work.joinable()) work.join();
    return api.destroy(model) == OCR_OK ? 0 : 1;
}
