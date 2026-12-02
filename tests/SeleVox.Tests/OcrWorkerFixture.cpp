#include "../../src/SeleVox.Ocr.Native/ocr.h"
#include "OcrWorkerFixtureFaults.h"
#include <windows.h>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>

namespace {
std::atomic<bool> cancelled{false};
HANDLE entered_load, entered_inference;
enum class Cleanup { normal, fail, abort, hang };
Cleanup cleanup;
bool wrong_text;

HANDLE signal_entry(const wchar_t *operation) {
    wchar_t name[128];
    swprintf_s(name, L"Local\\SeleVox.OcrFixture.%lu.%ls", GetCurrentProcessId(), operation);
    return CreateEventW(nullptr, TRUE, TRUE, name);
}

bool available(const char *model) {
    wchar_t path[32768];
    if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, model, -1, path, ARRAYSIZE(path))) return false;
    FILE *file = nullptr;
    if (_wfopen_s(&file, path, L"rb")) return false;
    const auto value = std::fgetc(file);
    std::fclose(file);
    return value == '1';
}
}

uint32_t ocr_abi_version() { return OCR_ABI_VERSION; }

ocr_status ocr_probe(const ocr_options *options) {
    if (strstr(options->model_path, "invalid")) return OCR_MODEL_ARCH;
    if (strstr(options->model_path, "probe-abort")) std::abort();
    if (strstr(options->model_path, "probe-hang")) Sleep(INFINITE);
    if (strstr(options->model_path, "unavailable") && !available(options->model_path)) return OCR_CUDA_NO_DEVICE;
    return OCR_OK;
}

ocr_status ocr_create(const ocr_options *options, ocr_handle *handle) {
    *handle = 0;
    std::fputs("Fixture noise on stdout", stdout);
    std::fflush(stdout);
    if (strstr(options->model_path, "unavailable") && !available(options->model_path)) return OCR_CUDA_UNAVAILABLE;
    if (strstr(options->model_path, "invalid")) return OCR_MODEL_ARCH;
    if (strstr(options->model_path, "load-hang")) {
        entered_load = signal_entry(L"load");
        Sleep(INFINITE);
    }
    if (strstr(options->model_path, "load-abort")) std::abort();
    if (strstr(options->model_path, "destroy-fail")) cleanup = Cleanup::fail;
    if (strstr(options->model_path, "destroy-abort")) cleanup = Cleanup::abort;
    if (strstr(options->model_path, "destroy-hang")) cleanup = Cleanup::hang;
    wrong_text = strstr(options->model_path, "wrong-text") != nullptr;
    *handle = 1;
    return OCR_OK;
}

ocr_status ocr_recognize(ocr_handle handle, const ocr_image *image, char **text) {
    if (handle != 1) return OCR_INVALID_HANDLE;
    *text = nullptr;
    switch (image->pixels[0]) {
    case 1: std::abort();
    case 2: Sleep(INFINITE); break;
    case 3: case 5:
        cancelled = false;
        if (entered_inference) CloseHandle(entered_inference);
        entered_inference = signal_entry(L"infer");
        while (!cancelled) Sleep(5);
        if (image->pixels[0] == 5) return OCR_CANCELLED;
        break; // Simulate success racing with cancellation on the client.
    case 4: return OCR_CUDA_UNAVAILABLE;
    case 6:
        *text = _strdup("\xff");
        return *text ? OCR_OK : OCR_HOST_MEMORY;
    case 7: return fixture_partial_header;
    case 8: return fixture_partial_body;
    case 9: return fixture_bad_version;
    case 10: return fixture_bad_id;
    case 11: return fixture_disconnect;
    }
    *text = _strdup(wrong_text ? "unrecognized" : " SeleVox OCR 123 \r\n");
    return *text ? OCR_OK : OCR_HOST_MEMORY;
}

ocr_status ocr_cancel(ocr_handle) { cancelled = true; return OCR_OK; }
ocr_status ocr_destroy(ocr_handle) {
    if (entered_inference) CloseHandle(entered_inference);
    if (cleanup == Cleanup::fail) return OCR_INFERENCE;
    if (cleanup == Cleanup::abort) std::abort();
    if (cleanup == Cleanup::hang) {
        const auto entered = signal_entry(L"destroy");
        Sleep(INFINITE);
        CloseHandle(entered);
    }
    return OCR_OK;
}
void ocr_free_text(char *text) { std::free(text); }
