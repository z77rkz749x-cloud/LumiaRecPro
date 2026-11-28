#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <objbase.h>
#include <wincodec.h>
#include <d3d11.h>
#include <d3d10.h>
#include <dxgi1_2.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <codecapi.h>

#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>
#include <math.h>

// Zero-import WIC GUID constants (avoids linking windowscodecs.lib / ole32.dll / oleaut32.dll).
static const GUID kCLSID_WICImagingFactory =
    { 0xcacaf262, 0x9370, 0x4615, { 0xa1, 0x3b, 0x9f, 0x55, 0x39, 0xda, 0x4c, 0x0a } };
static const GUID kGUID_ContainerFormatJpeg =
    { 0x19e4a5aa, 0x5662, 0x4fc5, { 0xa0, 0xc0, 0x17, 0x58, 0x02, 0x8e, 0x10, 0x57 } };
static const GUID kGUID_WICPixelFormat32bppBGRA =
    { 0x6fddc324, 0x4e03, 0x4bfe, { 0xb1, 0x85, 0x3d, 0x77, 0x76, 0x8d, 0xc9, 0x0f } };
static const GUID kGUID_WICPixelFormat32bppRGBA =
    { 0xf5c7ad2d, 0x6a8d, 0x43dd, { 0xa7, 0xa8, 0xa2, 0x99, 0x35, 0x26, 0x1a, 0xe9 } };

// Dynamically resolved entry points so the binary keeps pure OneCoreUAP API-set PE imports.
typedef HRESULT(WINAPI* PFN_D3D11CreateDevice)(
    IDXGIAdapter* pAdapter,
    D3D_DRIVER_TYPE DriverType,
    HMODULE Software,
    UINT Flags,
    const D3D_FEATURE_LEVEL* pFeatureLevels,
    UINT FeatureLevels,
    UINT SDKVersion,
    ID3D11Device** ppDevice,
    D3D_FEATURE_LEVEL* pFeatureLevel,
    ID3D11DeviceContext** ppImmediateContext);

typedef HRESULT(WINAPI* PFN_CreateDXGIFactory1)(REFIID riid, void** ppFactory);
typedef HRESULT(STDAPICALLTYPE* PFN_MFStartup)(ULONG Version, DWORD dwFlags);
typedef HRESULT(STDAPICALLTYPE* PFN_MFShutdown)(void);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateMediaType)(IMFMediaType** ppMFType);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateAttributes)(IMFAttributes** ppMFAttributes, UINT32 cInitialSize);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateSample)(IMFSample** ppIMFSample);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateMemoryBuffer)(DWORD cbMaxLength, IMFMediaBuffer** ppBuffer);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateAlignedMemoryBuffer)(DWORD cbMaxLength, DWORD fAlignmentFlags, IMFMediaBuffer** ppBuffer);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateDXGISurfaceBuffer)(
    REFIID riid,
    IUnknown* punkSurface,
    UINT uSubresourceIndex,
    BOOL fBottomUpWhenLinear,
    IMFMediaBuffer** ppBuffer);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateDXGIDeviceManager)(
    UINT* resetToken,
    IMFDXGIDeviceManager** ppDeviceManager);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateSinkWriterFromURL)(
    LPCWSTR pwszOutputURL,
    IMFByteStream* pByteStream,
    IMFAttributes* pAttributes,
    IMFSinkWriter** ppSinkWriter);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateSourceReaderFromURL)(
    LPCWSTR pwszURL,
    IMFAttributes* pAttributes,
    IMFSourceReader** ppSourceReader);

struct ApiTable {
    HMODULE hD3D11;
    HMODULE hDxgi;
    HMODULE hMfPlat;
    HMODULE hMfReadWrite;

    PFN_D3D11CreateDevice D3D11CreateDevice;
    PFN_CreateDXGIFactory1 CreateDXGIFactory1;
    PFN_MFStartup MFStartup;
    PFN_MFShutdown MFShutdown;
    PFN_MFCreateMediaType MFCreateMediaType;
    PFN_MFCreateAttributes MFCreateAttributes;
    PFN_MFCreateSample MFCreateSample;
    PFN_MFCreateMemoryBuffer MFCreateMemoryBuffer;
    PFN_MFCreateAlignedMemoryBuffer MFCreateAlignedMemoryBuffer;
    PFN_MFCreateDXGISurfaceBuffer MFCreateDXGISurfaceBuffer;
    PFN_MFCreateDXGIDeviceManager MFCreateDXGIDeviceManager;
    PFN_MFCreateSinkWriterFromURL MFCreateSinkWriterFromURL;
    PFN_MFCreateSourceReaderFromURL MFCreateSourceReaderFromURL;
};

static ApiTable g_api = {};
static HANDLE g_logFile = INVALID_HANDLE_VALUE;
static LARGE_INTEGER g_qpcFreq = {};
static LARGE_INTEGER g_startQpc = {};

template <typename T>
static void SafeRelease(T*& ptr) {
    if (ptr) {
        ptr->Release();
        ptr = nullptr;
    }
}

static void CopyWStr(wchar_t* dst, size_t dstChars, const wchar_t* src) {
    if (!dst || dstChars == 0) return;
    if (!src) {
        dst[0] = L'\0';
        return;
    }
    wcsncpy_s(dst, dstChars, src, _TRUNCATE);
}

static bool FileExistsW(const wchar_t* path) {
    if (!path || !path[0]) return false;
    DWORD attr = GetFileAttributesW(path);
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

static uint64_t GetFileSizeW64(const wchar_t* path) {
    if (!path || !path[0]) return 0;
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return 0;
    LARGE_INTEGER sz = {};
    uint64_t res = 0;
    if (GetFileSizeEx(h, &sz) && sz.QuadPart > 0) {
        res = (uint64_t)sz.QuadPart;
    }
    CloseHandle(h);
    return res;
}

static void WriteAllBytesAtomicW(const wchar_t* targetPath, const char* data, DWORD len) {
    if (!targetPath || !targetPath[0]) return;
    wchar_t tmpPath[640] = {};
    _snwprintf_s(tmpPath, _TRUNCATE, L"%s.tmp", targetPath);

    const DWORD shareAll = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
    HANDLE h = CreateFileW(tmpPath, GENERIC_WRITE, shareAll, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) {
        DWORD written = 0;
        WriteFile(h, data, len, &written, nullptr);
        CloseHandle(h);
        if (!MoveFileExW(tmpPath, targetPath, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
            DeleteFileW(tmpPath);
            HANDLE hDirect = CreateFileW(targetPath, GENERIC_WRITE, shareAll, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (hDirect != INVALID_HANDLE_VALUE) {
                WriteFile(hDirect, data, len, &written, nullptr);
                CloseHandle(hDirect);
            }
        }
    } else {
        HANDLE hDirect = CreateFileW(targetPath, GENERIC_WRITE, shareAll, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (hDirect != INVALID_HANDLE_VALUE) {
            DWORD written = 0;
            WriteFile(hDirect, data, len, &written, nullptr);
            CloseHandle(hDirect);
        }
    }
}

static void InitLog(const wchar_t* logPath) {
    QueryPerformanceFrequency(&g_qpcFreq);
    QueryPerformanceCounter(&g_startQpc);
    if (logPath && logPath[0]) {
        g_logFile = CreateFileW(logPath, GENERIC_WRITE,
                                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    }
}

static void CloseLog() {
    if (g_logFile != INVALID_HANDLE_VALUE) {
        FlushFileBuffers(g_logFile);
        CloseHandle(g_logFile);
        g_logFile = INVALID_HANDLE_VALUE;
    }
}

static double ElapsedMs() {
    LARGE_INTEGER now = {};
    QueryPerformanceCounter(&now);
    if (g_qpcFreq.QuadPart <= 0) return 0.0;
    return (double)(now.QuadPart - g_startQpc.QuadPart) * 1000.0 / (double)g_qpcFreq.QuadPart;
}

static void LogMsg(const char* fmt, ...) {
    if (g_logFile == INVALID_HANDLE_VALUE) return;
    char body[1024] = {};
    va_list args;
    va_start(args, fmt);
    vsnprintf(body, sizeof(body) - 1, fmt, args);
    va_end(args);

    double sec = ElapsedMs() / 1000.0;
    char line[1152] = {};
    int n = _snprintf_s(line, _TRUNCATE, "[%.3fs] %s\r\n", sec, body);
    if (n > 0) {
        DWORD written = 0;
        WriteFile(g_logFile, line, (DWORD)n, &written, nullptr);
        if (sec < 20.0 ||
            strstr(body, "failed") ||
            strstr(body, "Selected") ||
            strstr(body, "starting") ||
            strstr(body, "finished") ||
            strstr(body, "Fallback") ||
            strstr(body, "Detach") ||
            strstr(body, "Probe") ||
            strstr(body, "Abort") ||
            strstr(body, "OK")) {
            FlushFileBuffers(g_logFile);
        }
    }
}

static bool LoadApis() {
    g_api.hD3D11 = LoadLibraryExW(L"d3d11.dll", nullptr, 0);
    g_api.hDxgi = LoadLibraryExW(L"dxgi.dll", nullptr, 0);
    g_api.hMfPlat = LoadLibraryExW(L"mfplat.dll", nullptr, 0);
    g_api.hMfReadWrite = LoadLibraryExW(L"mfreadwrite.dll", nullptr, 0);

    if (!g_api.hD3D11 || !g_api.hMfPlat || !g_api.hMfReadWrite) {
        LogMsg("LoadLibraryExW failed: d3d11=%p mfplat=%p mfreadwrite=%p gle=%lu",
               g_api.hD3D11, g_api.hMfPlat, g_api.hMfReadWrite, GetLastError());
        return false;
    }

    g_api.D3D11CreateDevice = (PFN_D3D11CreateDevice)GetProcAddress(g_api.hD3D11, "D3D11CreateDevice");
    if (g_api.hDxgi) {
        g_api.CreateDXGIFactory1 = (PFN_CreateDXGIFactory1)GetProcAddress(g_api.hDxgi, "CreateDXGIFactory1");
    }
    g_api.MFStartup = (PFN_MFStartup)GetProcAddress(g_api.hMfPlat, "MFStartup");
    g_api.MFShutdown = (PFN_MFShutdown)GetProcAddress(g_api.hMfPlat, "MFShutdown");
    g_api.MFCreateMediaType = (PFN_MFCreateMediaType)GetProcAddress(g_api.hMfPlat, "MFCreateMediaType");
    g_api.MFCreateAttributes = (PFN_MFCreateAttributes)GetProcAddress(g_api.hMfPlat, "MFCreateAttributes");
    g_api.MFCreateSample = (PFN_MFCreateSample)GetProcAddress(g_api.hMfPlat, "MFCreateSample");
    g_api.MFCreateMemoryBuffer = (PFN_MFCreateMemoryBuffer)GetProcAddress(g_api.hMfPlat, "MFCreateMemoryBuffer");
    g_api.MFCreateAlignedMemoryBuffer = (PFN_MFCreateAlignedMemoryBuffer)GetProcAddress(g_api.hMfPlat, "MFCreateAlignedMemoryBuffer");
    g_api.MFCreateDXGISurfaceBuffer = (PFN_MFCreateDXGISurfaceBuffer)GetProcAddress(g_api.hMfPlat, "MFCreateDXGISurfaceBuffer");
    g_api.MFCreateDXGIDeviceManager = (PFN_MFCreateDXGIDeviceManager)GetProcAddress(g_api.hMfPlat, "MFCreateDXGIDeviceManager");
    g_api.MFCreateSinkWriterFromURL = (PFN_MFCreateSinkWriterFromURL)GetProcAddress(g_api.hMfReadWrite, "MFCreateSinkWriterFromURL");
    g_api.MFCreateSourceReaderFromURL = (PFN_MFCreateSourceReaderFromURL)GetProcAddress(g_api.hMfReadWrite, "MFCreateSourceReaderFromURL");

    bool ok = g_api.D3D11CreateDevice &&
              g_api.MFStartup &&
              g_api.MFShutdown &&
              g_api.MFCreateMediaType &&
              g_api.MFCreateAttributes &&
              g_api.MFCreateSample &&
              g_api.MFCreateMemoryBuffer &&
              g_api.MFCreateSinkWriterFromURL &&
              g_api.MFCreateSourceReaderFromURL;

    if (!ok) {
        LogMsg("Missing core MF/D3D11 export (dxgiSurf=%p dxgiMgr=%p dxgiFact=%p)",
               g_api.MFCreateDXGISurfaceBuffer, g_api.MFCreateDXGIDeviceManager, g_api.CreateDXGIFactory1);
    }
    return ok;
}

static void ComputeTargetDimensions(UINT srcW, UINT srcH, int resPreset, bool strict16, UINT* outW, UINT* outH) {
    if (srcW == 0 || srcH == 0) {
        srcW = 720;
        srcH = 1280;
    }

    UINT maxShortEdge = 0x7FFFFFFFu;
    switch (resPreset) {
        case 0: maxShortEdge = 0x7FFFFFFFu; break; // Native
        case 1: maxShortEdge = 1080; break;        // FullHD 1080p
        case 2: maxShortEdge = 720; break;         // HD 720p
        case 3: maxShortEdge = 480; break;         // SD 480p
        case 4: maxShortEdge = 360; break;         // Compact 360p
        default: maxShortEdge = 720; break;
    }

    UINT shortEdge = (srcW < srcH) ? srcW : srcH;
    double scale = (shortEdge > maxShortEdge) ? ((double)maxShortEdge / (double)shortEdge) : 1.0;

    UINT rawW = (UINT)((double)srcW * scale + 0.5);
    UINT rawH = (UINT)((double)srcH * scale + 0.5);

    // Align down to multiples of 16 for Qualcomm/ARM32 H.264 macroblock compatibility.
    // Preserve exact 1080 when strict16 is false (standard 1080p).
    UINT w = (!strict16 && rawW == 1080u) ? 1080u : ((rawW / 16u) * 16u);
    UINT h = (!strict16 && rawH == 1080u) ? 1080u : ((rawH / 16u) * 16u);
    if (w < 160u) w = 160u;
    if (h < 160u) h = 160u;

    *outW = w;
    *outH = h;
}

static void ComputeAspectRect(UINT srcW, UINT srcH, UINT dstW, UINT dstH, RECT* srcRect, RECT* dstRect) {
    srcRect->left = 0;
    srcRect->top = 0;
    srcRect->right = (LONG)srcW;
    srcRect->bottom = (LONG)srcH;

    if (srcW == 0 || srcH == 0 || dstW == 0 || dstH == 0) {
        dstRect->left = 0;
        dstRect->top = 0;
        dstRect->right = (LONG)dstW;
        dstRect->bottom = (LONG)dstH;
        return;
    }

    double srcAspect = (double)srcW / (double)srcH;
    double dstAspect = (double)dstW / (double)dstH;

    UINT fitW = dstW;
    UINT fitH = dstH;
    if (srcAspect > dstAspect) {
        fitH = (UINT)((double)dstW / srcAspect + 0.5);
        fitH = (fitH / 2u) * 2u;
        if (fitH < 2u) fitH = 2u;
        if (fitH > dstH) fitH = dstH;
    } else if (srcAspect < dstAspect) {
        fitW = (UINT)((double)dstH * srcAspect + 0.5);
        fitW = (fitW / 2u) * 2u;
        if (fitW < 2u) fitW = 2u;
        if (fitW > dstW) fitW = dstW;
    }

    LONG x0 = ((LONG)(dstW - fitW) / 2) & ~1L;
    LONG y0 = ((LONG)(dstH - fitH) / 2) & ~1L;
    dstRect->left = x0;
    dstRect->top = y0;
    dstRect->right = x0 + (LONG)fitW;
    dstRect->bottom = y0 + (LONG)fitH;
}

static HRESULT CreateH264OutputMediaType(UINT width, UINT height, UINT fps, UINT bitrate, int profileMode, IMFMediaType** ppType) {
    IMFMediaType* type = nullptr;
    HRESULT hr = g_api.MFCreateMediaType(&type);
    if (FAILED(hr)) return hr;

    hr = type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_AVG_BITRATE, bitrate);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (SUCCEEDED(hr)) hr = MFSetAttributeSize(type, MF_MT_FRAME_SIZE, width, height);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(type, MF_MT_FRAME_RATE, fps, 1);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(type, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    if (SUCCEEDED(hr)) {
        if (profileMode == 1) {
            type->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base);
        } else if (profileMode == 2) {
            type->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main);
        }
    }

    if (SUCCEEDED(hr)) {
        *ppType = type;
    } else {
        SafeRelease(type);
    }
    return hr;
}

static HRESULT CreateUncompressedInputMediaType(const GUID& subtype, UINT width, UINT height, UINT fps, UINT stride, IMFMediaType** ppType) {
    IMFMediaType* type = nullptr;
    HRESULT hr = g_api.MFCreateMediaType(&type);
    if (FAILED(hr)) return hr;

    UINT sampleSize = (subtype == MFVideoFormat_NV12) ? (width * height * 3u / 2u) : (width * height * 4u);

    hr = type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = type->SetGUID(MF_MT_SUBTYPE, subtype);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (SUCCEEDED(hr)) hr = MFSetAttributeSize(type, MF_MT_FRAME_SIZE, width, height);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(type, MF_MT_FRAME_RATE, fps, 1);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(type, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_DEFAULT_STRIDE, stride);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_FIXED_SIZE_SAMPLES, TRUE);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_SAMPLE_SIZE, sampleSize);

    if (SUCCEEDED(hr)) {
        *ppType = type;
    } else {
        SafeRelease(type);
    }
    return hr;
}

static const int kRingSize = 12;

enum EncoderTier {
    TIER_GPU_NV12 = 1,
    TIER_GPU_RGB32 = 2,
    TIER_CPU_NV12_HW = 3,
    TIER_CPU_RGB32 = 4,
    TIER_WIC_JPEG = 99
};

static const char* TierName(int tier, bool hw) {
    switch (tier) {
        case TIER_GPU_NV12: return "GPU-NV12";
        case TIER_GPU_RGB32: return "GPU-RGB32";
        case TIER_CPU_NV12_HW: return hw ? "CPU-NV12-HW" : "CPU-NV12-SW";
        case TIER_CPU_RGB32: return hw ? "CPU-RGB32-HW" : "CPU-RGB32-SW";
        case TIER_WIC_JPEG: return "DXGI-JPEG";
        default: return "Unknown";
    }
}

static const char* ProfileName(int profileMode) {
    switch (profileMode) {
        case 1: return "Base";
        case 2: return "Main";
        default: return "Auto";
    }
}

struct CaptureOptions {
    wchar_t outPath[512];
    wchar_t statusPath[512];
    wchar_t stopFlagPath[512];
    wchar_t doneFlagPath[512];
    wchar_t logPath[512];
    wchar_t detachStatusPath[512];
    wchar_t framesDir[512];
    wchar_t configPath[512];
    int resPreset;
    UINT targetFps;
    UINT bitrateBps;
    int maxSeconds;
    double speed;
    bool detach;
};

struct VideoPipeline {
    ID3D11Device* device;
    ID3D11DeviceContext* ctx;
    IDXGIOutputDuplication* dupl;
    IMFDXGIDeviceManager* dxgiMgr;
    UINT resetToken;

    ID3D11VideoDevice* videoDev;
    ID3D11VideoContext* videoCtx;
    ID3D11VideoProcessorEnumerator* vpEnum;
    ID3D11VideoProcessor* vp;
    UINT vpSrcW;
    UINT vpSrcH;
    UINT vpOutW;
    UINT vpOutH;
    bool vpOutputNv12;

    ID3D11Texture2D* lastDesktopTex;
    ID3D11VideoProcessorInputView* lastDesktopVpIn;
    UINT srcW;
    UINT srcH;
    DXGI_FORMAT srcFormat;
    bool hasDesktopFrame;

    UINT outW;
    UINT outH;
    UINT fps;
    UINT bitrate;

    int activeTier;
    bool hardwareTransforms;
    int profileMode;
    IMFSinkWriter* writer;
    DWORD streamIndex;

    // GPU tier ring buffers + COM refcount slot protection
    ID3D11Texture2D* gpuRing[kRingSize];
    ID3D11VideoProcessorOutputView* gpuVpOut[kRingSize];
    ULONG gpuRingBaseRefs[kRingSize];
    UINT ringIdx;

    // CPU fallback + WIC JPEG staging + scaling
    ID3D11Texture2D* gpuScaledBgra;
    ID3D11VideoProcessorOutputView* gpuScaledVpOut;
    ID3D11Texture2D* stagingTex;
    UINT stagingW;
    UINT stagingH;
    DXGI_FORMAT stagingFmt;
    UINT* xMap;
    UINT* yMap;
    UINT mapSrcW;
    UINT mapSrcH;
    UINT mapOutW;
    UINT mapOutH;
    RECT mapDstRect;
};

static const int kFpsWindow = 32;

struct RollingFpsTracker {
    LONGLONG qpc[kFpsWindow];
    int count;
    int head;

    void Reset() {
        count = 0;
        head = 0;
        memset(qpc, 0, sizeof(qpc));
    }

    void Push(LONGLONG nowQpc) {
        qpc[head] = nowQpc;
        head = (head + 1) % kFpsWindow;
        if (count < kFpsWindow) count++;
    }

    double ComputeFps(uint64_t totalFrames, double totalSec) const {
        if (count >= 2 && g_qpcFreq.QuadPart > 0) {
            int oldestIdx = (head - count + kFpsWindow) % kFpsWindow;
            int newestIdx = (head - 1 + kFpsWindow) % kFpsWindow;
            LONGLONG dt = qpc[newestIdx] - qpc[oldestIdx];
            if (dt > 0) {
                double winSec = (double)dt / (double)g_qpcFreq.QuadPart;
                if (winSec > 0.02) {
                    return (double)(count - 1) / winSec;
                }
            }
        }
        return (totalSec > 0.05) ? ((double)totalFrames / totalSec) : 0.0;
    }
};

static ULONG GetComRefCount(IUnknown* obj) {
    if (!obj) return 0;
    obj->AddRef();
    return obj->Release();
}

static void RefreshGpuRingBaseRefs(VideoPipeline& p) {
    for (int i = 0; i < kRingSize; i++) {
        p.gpuRingBaseRefs[i] = p.gpuRing[i] ? GetComRefCount(p.gpuRing[i]) : 0;
    }
}

static UINT AcquireFreeRingSlot(VideoPipeline& p) {
    for (int waitPass = 0; waitPass < 6; waitPass++) {
        for (int offset = 0; offset < kRingSize; offset++) {
            UINT slot = (p.ringIdx + (UINT)offset) % (UINT)kRingSize;
            if (!p.gpuRing[slot]) continue;
            ULONG curRefs = GetComRefCount(p.gpuRing[slot]);
            if (p.gpuRingBaseRefs[slot] == 0 || curRefs <= p.gpuRingBaseRefs[slot]) {
                p.ringIdx = (slot + 1u) % (UINT)kRingSize;
                return slot;
            }
        }
        Sleep(2);
    }
    UINT fallbackSlot = p.ringIdx % (UINT)kRingSize;
    p.ringIdx = (fallbackSlot + 1u) % (UINT)kRingSize;
    return fallbackSlot;
}

static void ReleaseVpResources(VideoPipeline& p) {
    SafeRelease(p.lastDesktopVpIn);
    for (int i = 0; i < kRingSize; i++) {
        SafeRelease(p.gpuVpOut[i]);
    }
    SafeRelease(p.gpuScaledVpOut);
    SafeRelease(p.vp);
    SafeRelease(p.vpEnum);
    p.vpSrcW = 0;
    p.vpSrcH = 0;
    RefreshGpuRingBaseRefs(p);
}

static bool EnsureDesktopTex(VideoPipeline& p, UINT w, UINT h, DXGI_FORMAT fmt) {
    if (p.lastDesktopTex && p.srcW == w && p.srcH == h && p.srcFormat == fmt) {
        return true;
    }

    SafeRelease(p.lastDesktopVpIn);
    SafeRelease(p.lastDesktopTex);

    D3D11_TEXTURE2D_DESC desc = {};
    desc.Width = w;
    desc.Height = h;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = fmt;
    desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DEFAULT;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;

    HRESULT hr = p.device->CreateTexture2D(&desc, nullptr, &p.lastDesktopTex);
    if (FAILED(hr)) {
        desc.BindFlags = 0;
        hr = p.device->CreateTexture2D(&desc, nullptr, &p.lastDesktopTex);
    }
    if (FAILED(hr)) {
        LogMsg("CreateTexture2D(lastDesktopTex %ux%u fmt=%u) failed: 0x%08X", w, h, (UINT)fmt, hr);
        return false;
    }

    p.srcW = w;
    p.srcH = h;
    p.srcFormat = fmt;
    return true;
}

static bool EnsureVideoProcessorForCurrentSource(VideoPipeline& p, bool outputNv12) {
    if (!p.videoDev || !p.videoCtx || !p.lastDesktopTex) return false;

    if (p.vp && p.vpEnum && p.vpSrcW == p.srcW && p.vpSrcH == p.srcH &&
        p.vpOutW == p.outW && p.vpOutH == p.outH && p.vpOutputNv12 == outputNv12) {
        if (!p.lastDesktopVpIn) {
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd = {};
            ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            ivd.Texture2D.MipSlice = 0;
            HRESULT hr = p.videoDev->CreateVideoProcessorInputView(p.lastDesktopTex, p.vpEnum, &ivd, &p.lastDesktopVpIn);
            if (FAILED(hr)) {
                LogMsg("CreateVideoProcessorInputView failed: 0x%08X", hr);
                return false;
            }
        }
        return true;
    }

    ReleaseVpResources(p);

    D3D11_VIDEO_PROCESSOR_CONTENT_DESC cdesc = {};
    cdesc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    cdesc.InputFrameRate.Numerator = p.fps;
    cdesc.InputFrameRate.Denominator = 1;
    cdesc.InputWidth = p.srcW;
    cdesc.InputHeight = p.srcH;
    cdesc.OutputFrameRate.Numerator = p.fps;
    cdesc.OutputFrameRate.Denominator = 1;
    cdesc.OutputWidth = p.outW;
    cdesc.OutputHeight = p.outH;
    cdesc.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;

    HRESULT hr = p.videoDev->CreateVideoProcessorEnumerator(&cdesc, &p.vpEnum);
    if (FAILED(hr)) {
        LogMsg("CreateVideoProcessorEnumerator(%ux%u -> %ux%u) failed: 0x%08X", p.srcW, p.srcH, p.outW, p.outH, hr);
        return false;
    }

    hr = p.videoDev->CreateVideoProcessor(p.vpEnum, 0, &p.vp);
    if (FAILED(hr)) {
        LogMsg("CreateVideoProcessor failed: 0x%08X", hr);
        ReleaseVpResources(p);
        return false;
    }

    D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd = {};
    ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
    hr = p.videoDev->CreateVideoProcessorInputView(p.lastDesktopTex, p.vpEnum, &ivd, &p.lastDesktopVpIn);
    if (FAILED(hr)) {
        LogMsg("CreateVideoProcessorInputView(init) failed: 0x%08X", hr);
        ReleaseVpResources(p);
        return false;
    }

    if (p.activeTier == TIER_GPU_NV12 || p.activeTier == TIER_GPU_RGB32) {
        for (int i = 0; i < kRingSize; i++) {
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd = {};
            ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            hr = p.videoDev->CreateVideoProcessorOutputView(p.gpuRing[i], p.vpEnum, &ovd, &p.gpuVpOut[i]);
            if (FAILED(hr)) {
                LogMsg("CreateVideoProcessorOutputView(ring[%d]) failed: 0x%08X", i, hr);
                ReleaseVpResources(p);
                return false;
            }
        }
        RefreshGpuRingBaseRefs(p);
    } else if (p.gpuScaledBgra) {
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd = {};
        ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        hr = p.videoDev->CreateVideoProcessorOutputView(p.gpuScaledBgra, p.vpEnum, &ovd, &p.gpuScaledVpOut);
        if (FAILED(hr)) {
            LogMsg("CreateVideoProcessorOutputView(scaledBgra) failed: 0x%08X", hr);
            ReleaseVpResources(p);
            return false;
        }
    }

    RECT srcRect = {};
    RECT dstRect = {};
    ComputeAspectRect(p.srcW, p.srcH, p.outW, p.outH, &srcRect, &dstRect);
    RECT fullTarget = { 0, 0, (LONG)p.outW, (LONG)p.outH };

    p.videoCtx->VideoProcessorSetStreamFrameFormat(p.vp, 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
    p.videoCtx->VideoProcessorSetStreamSourceRect(p.vp, 0, TRUE, &srcRect);
    p.videoCtx->VideoProcessorSetStreamDestRect(p.vp, 0, TRUE, &dstRect);
    p.videoCtx->VideoProcessorSetOutputTargetRect(p.vp, TRUE, &fullTarget);

    D3D11_VIDEO_COLOR bg = {};
    if (outputNv12) {
        bg.YCbCr.Y = 0.0625f;
        bg.YCbCr.Cb = 0.5f;
        bg.YCbCr.Cr = 0.5f;
        bg.YCbCr.A = 1.0f;
        p.videoCtx->VideoProcessorSetOutputBackgroundColor(p.vp, TRUE, &bg);
    } else {
        bg.RGBA.A = 1.0f;
        p.videoCtx->VideoProcessorSetOutputBackgroundColor(p.vp, FALSE, &bg);
    }

    D3D11_VIDEO_PROCESSOR_COLOR_SPACE inCs = {};
    inCs.Usage = 0;
    inCs.RGB_Range = 0;
    inCs.YCbCr_Matrix = 1;
    p.videoCtx->VideoProcessorSetStreamColorSpace(p.vp, 0, &inCs);

    D3D11_VIDEO_PROCESSOR_COLOR_SPACE outCs = {};
    outCs.Usage = 0;
    outCs.RGB_Range = 0;
    outCs.YCbCr_Matrix = outputNv12 ? 1 : 0;
    p.videoCtx->VideoProcessorSetOutputColorSpace(p.vp, &outCs);

    p.vpSrcW = p.srcW;
    p.vpSrcH = p.srcH;
    p.vpOutW = p.outW;
    p.vpOutH = p.outH;
    p.vpOutputNv12 = outputNv12;
    return true;
}

static bool InitDuplication(VideoPipeline& p) {
    SafeRelease(p.dupl);

    IDXGIDevice* dxgiDev = nullptr;
    IDXGIAdapter* adapter = nullptr;
    HRESULT hr = p.device->QueryInterface(__uuidof(IDXGIDevice), (void**)&dxgiDev);
    if (FAILED(hr)) {
        LogMsg("QI IDXGIDevice failed: 0x%08X", hr);
        return false;
    }

    hr = dxgiDev->GetParent(__uuidof(IDXGIAdapter), (void**)&adapter);
    SafeRelease(dxgiDev);
    if (FAILED(hr) || !adapter) {
        LogMsg("GetParent IDXGIAdapter failed: 0x%08X", hr);
        return false;
    }

    HRESULT lastDuplHr = E_FAIL;
    for (UINT outIdx = 0; outIdx < 4; outIdx++) {
        IDXGIOutput* output = nullptr;
        HRESULT hrEnum = adapter->EnumOutputs(outIdx, &output);
        if (FAILED(hrEnum) || !output) {
            if (outIdx == 0) {
                lastDuplHr = hrEnum;
            }
            break;
        }

        IDXGIOutput1* output1 = nullptr;
        HRESULT hrQi = output->QueryInterface(__uuidof(IDXGIOutput1), (void**)&output1);
        SafeRelease(output);
        if (FAILED(hrQi) || !output1) {
            lastDuplHr = hrQi;
            continue;
        }

        HRESULT hrDupl = output1->DuplicateOutput(p.device, &p.dupl);
        SafeRelease(output1);
        if (SUCCEEDED(hrDupl) && p.dupl) {
            DXGI_OUTDUPL_DESC dd = {};
            p.dupl->GetDesc(&dd);
            LogMsg("DXGI DuplicateOutput OK (output=%u, %ux%u fmt=%u rot=%d)",
                   outIdx, dd.ModeDesc.Width, dd.ModeDesc.Height, (UINT)dd.ModeDesc.Format, (int)dd.Rotation);
            SafeRelease(adapter);
            return true;
        }
        lastDuplHr = hrDupl;
    }

    SafeRelease(adapter);
    LogMsg("DuplicateOutput failed across outputs: 0x%08X", lastDuplHr);
    return false;
}

// Returns: 1 = updated frame, 0 = timeout/no visual change, -1 = access lost / error
static int TryAcquireFrame(VideoPipeline& p, UINT timeoutMs, bool* resolutionChanged) {
    if (resolutionChanged) *resolutionChanged = false;
    if (!p.dupl) return -1;

    IDXGIResource* res = nullptr;
    DXGI_OUTDUPL_FRAME_INFO info = {};
    HRESULT hr = p.dupl->AcquireNextFrame(timeoutMs, &info, &res);
    if (hr == DXGI_ERROR_WAIT_TIMEOUT) {
        return 0;
    }
    if (hr == DXGI_ERROR_ACCESS_LOST || FAILED(hr)) {
        SafeRelease(res);
        return -1;
    }

    bool updated = false;
    if (res) {
        ID3D11Texture2D* gpuTex = nullptr;
        if (SUCCEEDED(res->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&gpuTex))) {
            D3D11_TEXTURE2D_DESC desc = {};
            gpuTex->GetDesc(&desc);
            if (p.srcW != desc.Width || p.srcH != desc.Height) {
                if (resolutionChanged) *resolutionChanged = true;
            }
            bool frameHasPixels = (!p.hasDesktopFrame || info.LastPresentTime.QuadPart != 0 || info.AccumulatedFrames > 0);
            if (frameHasPixels && EnsureDesktopTex(p, desc.Width, desc.Height, desc.Format)) {
                p.ctx->CopyResource(p.lastDesktopTex, gpuTex);
                p.hasDesktopFrame = true;
                updated = (info.LastPresentTime.QuadPart != 0 || info.AccumulatedFrames > 0);
            }
            SafeRelease(gpuTex);
        }
        SafeRelease(res);
    }

    p.dupl->ReleaseFrame();
    return updated ? 1 : 0;
}

static bool IsRgbaFormat(DXGI_FORMAT fmt) {
    return fmt == DXGI_FORMAT_R8G8B8A8_UNORM || fmt == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB;
}

static bool IsDirectBgraFormat(DXGI_FORMAT fmt) {
    return fmt == DXGI_FORMAT_B8G8R8A8_UNORM || fmt == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
}

static void EnsureCpuScaleMap(VideoPipeline& p) {
    if (p.xMap && p.yMap && p.mapSrcW == p.srcW && p.mapSrcH == p.srcH && p.mapOutW == p.outW && p.mapOutH == p.outH) {
        return;
    }
    free(p.xMap);
    free(p.yMap);
    p.xMap = (UINT*)malloc(sizeof(UINT) * p.outW);
    p.yMap = (UINT*)malloc(sizeof(UINT) * p.outH);
    p.mapSrcW = p.srcW;
    p.mapSrcH = p.srcH;
    p.mapOutW = p.outW;
    p.mapOutH = p.outH;

    RECT srcR = {};
    RECT dstR = {};
    ComputeAspectRect(p.srcW, p.srcH, p.outW, p.outH, &srcR, &dstR);
    p.mapDstRect = dstR;

    UINT fitW = (UINT)(dstR.right - dstR.left);
    UINT fitH = (UINT)(dstR.bottom - dstR.top);
    if (fitW == 0) fitW = 1;
    if (fitH == 0) fitH = 1;

    for (UINT x = 0; x < p.outW; x++) {
        if ((LONG)x < dstR.left || (LONG)x >= dstR.right) {
            p.xMap[x] = 0xFFFFFFFFu;
        } else {
            UINT sx = (UINT)(((uint64_t)((LONG)x - dstR.left) * p.srcW) / fitW);
            if (sx >= p.srcW) sx = p.srcW - 1;
            p.xMap[x] = sx;
        }
    }
    for (UINT y = 0; y < p.outH; y++) {
        if ((LONG)y < dstR.top || (LONG)y >= dstR.bottom) {
            p.yMap[y] = 0xFFFFFFFFu;
        } else {
            UINT sy = (UINT)(((uint64_t)((LONG)y - dstR.top) * p.srcH) / fitH);
            if (sy >= p.srcH) sy = p.srcH - 1;
            p.yMap[y] = sy;
        }
    }
}

static bool EnsureCpuStaging(VideoPipeline& p, UINT w, UINT h, DXGI_FORMAT fmt) {
    if (p.stagingTex && p.stagingW == w && p.stagingH == h && p.stagingFmt == fmt) {
        return true;
    }
    SafeRelease(p.stagingTex);
    D3D11_TEXTURE2D_DESC sd = {};
    sd.Width = w;
    sd.Height = h;
    sd.MipLevels = 1;
    sd.ArraySize = 1;
    sd.Format = fmt;
    sd.SampleDesc.Count = 1;
    sd.Usage = D3D11_USAGE_STAGING;
    sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    HRESULT hr = p.device->CreateTexture2D(&sd, nullptr, &p.stagingTex);
    if (FAILED(hr)) {
        LogMsg("CreateTexture2D(staging %ux%u fmt=%u) failed: 0x%08X", w, h, (UINT)fmt, hr);
        return false;
    }
    p.stagingW = w;
    p.stagingH = h;
    p.stagingFmt = fmt;
    return true;
}

static inline void ReadPixelRgb(const BYTE* px, bool srcIsRgba, int* outR, int* outG, int* outB) {
    if (srcIsRgba) {
        *outR = px[0];
        *outG = px[1];
        *outB = px[2];
    } else {
        *outB = px[0];
        *outG = px[1];
        *outR = px[2];
    }
}

static void ConvertBgraToNv12(const BYTE* srcData, UINT srcPitch, UINT srcW, UINT srcH,
                              BYTE* dstNv12, UINT outW, UINT outH,
                              const UINT* xMap, const UINT* yMap, bool directSameSize, bool srcIsRgba) {
    BYTE* dstY = dstNv12;
    BYTE* dstUV = dstNv12 + (outW * outH);

    if (directSameSize) {
        for (UINT y = 0; y < outH; y++) {
            const BYTE* row = srcData + y * srcPitch;
            BYTE* yLine = dstY + y * outW;
            if ((y & 1u) == 0) {
                BYTE* uvLine = dstUV + (y >> 1) * outW;
                for (UINT x = 0; x < outW; x += 2) {
                    int r0, g0, b0, r1, g1, b1;
                    ReadPixelRgb(row + x * 4, srcIsRgba, &r0, &g0, &b0);
                    ReadPixelRgb(row + (x + 1) * 4, srcIsRgba, &r1, &g1, &b1);

                    yLine[x] = (BYTE)(((66 * r0 + 129 * g0 + 25 * b0 + 128) >> 8) + 16);
                    yLine[x + 1] = (BYTE)(((66 * r1 + 129 * g1 + 25 * b1 + 128) >> 8) + 16);

                    uvLine[x] = (BYTE)(((-38 * r0 - 74 * g0 + 112 * b0 + 128) >> 8) + 128);
                    uvLine[x + 1] = (BYTE)(((112 * r0 - 94 * g0 - 18 * b0 + 128) >> 8) + 128);
                }
            } else {
                for (UINT x = 0; x < outW; x += 2) {
                    int r0, g0, b0, r1, g1, b1;
                    ReadPixelRgb(row + x * 4, srcIsRgba, &r0, &g0, &b0);
                    ReadPixelRgb(row + (x + 1) * 4, srcIsRgba, &r1, &g1, &b1);
                    yLine[x] = (BYTE)(((66 * r0 + 129 * g0 + 25 * b0 + 128) >> 8) + 16);
                    yLine[x + 1] = (BYTE)(((66 * r1 + 129 * g1 + 25 * b1 + 128) >> 8) + 16);
                }
            }
        }
    } else {
        for (UINT y = 0; y < outH; y++) {
            UINT sy = yMap[y];
            BYTE* yLine = dstY + y * outW;
            if (sy == 0xFFFFFFFFu) {
                memset(yLine, 16, outW);
                if ((y & 1u) == 0) {
                    memset(dstUV + (y >> 1) * outW, 128, outW);
                }
                continue;
            }
            const BYTE* row = srcData + sy * srcPitch;
            if ((y & 1u) == 0) {
                BYTE* uvLine = dstUV + (y >> 1) * outW;
                for (UINT x = 0; x < outW; x += 2) {
                    UINT sx0 = xMap[x];
                    UINT sx1 = xMap[x + 1];
                    if (sx0 == 0xFFFFFFFFu || sx1 == 0xFFFFFFFFu) {
                        yLine[x] = 16;
                        yLine[x + 1] = 16;
                        uvLine[x] = 128;
                        uvLine[x + 1] = 128;
                    } else {
                        int r0, g0, b0, r1, g1, b1;
                        ReadPixelRgb(row + sx0 * 4, srcIsRgba, &r0, &g0, &b0);
                        ReadPixelRgb(row + sx1 * 4, srcIsRgba, &r1, &g1, &b1);

                        yLine[x] = (BYTE)(((66 * r0 + 129 * g0 + 25 * b0 + 128) >> 8) + 16);
                        yLine[x + 1] = (BYTE)(((66 * r1 + 129 * g1 + 25 * b1 + 128) >> 8) + 16);

                        uvLine[x] = (BYTE)(((-38 * r0 - 74 * g0 + 112 * b0 + 128) >> 8) + 128);
                        uvLine[x + 1] = (BYTE)(((112 * r0 - 94 * g0 - 18 * b0 + 128) >> 8) + 128);
                    }
                }
            } else {
                for (UINT x = 0; x < outW; x += 2) {
                    UINT sx0 = xMap[x];
                    UINT sx1 = xMap[x + 1];
                    if (sx0 == 0xFFFFFFFFu || sx1 == 0xFFFFFFFFu) {
                        yLine[x] = 16;
                        yLine[x + 1] = 16;
                    } else {
                        int r0, g0, b0, r1, g1, b1;
                        ReadPixelRgb(row + sx0 * 4, srcIsRgba, &r0, &g0, &b0);
                        ReadPixelRgb(row + sx1 * 4, srcIsRgba, &r1, &g1, &b1);
                        yLine[x] = (BYTE)(((66 * r0 + 129 * g0 + 25 * b0 + 128) >> 8) + 16);
                        yLine[x + 1] = (BYTE)(((66 * r1 + 129 * g1 + 25 * b1 + 128) >> 8) + 16);
                    }
                }
            }
        }
    }
}

static void CopyScaleBgra(const BYTE* srcData, UINT srcPitch,
                          BYTE* dstBgra, UINT outW, UINT outH,
                          const UINT* xMap, const UINT* yMap, bool directSameSize, bool srcIsRgba) {
    UINT dstPitch = outW * 4u;
    if (directSameSize) {
        if (!srcIsRgba) {
            if (srcPitch == dstPitch) {
                memcpy(dstBgra, srcData, (size_t)dstPitch * outH);
            } else {
                for (UINT y = 0; y < outH; y++) {
                    memcpy(dstBgra + y * dstPitch, srcData + y * srcPitch, dstPitch);
                }
            }
        } else {
            for (UINT y = 0; y < outH; y++) {
                const uint32_t* s = (const uint32_t*)(srcData + y * srcPitch);
                uint32_t* d = (uint32_t*)(dstBgra + y * dstPitch);
                for (UINT x = 0; x < outW; x++) {
                    uint32_t px = s[x];
                    d[x] = (px & 0xFF00FF00u) | ((px & 0x00FF0000u) >> 16) | ((px & 0x000000FFu) << 16);
                }
            }
        }
        return;
    }

    for (UINT y = 0; y < outH; y++) {
        UINT sy = yMap[y];
        uint32_t* dstRow = (uint32_t*)(dstBgra + y * dstPitch);
        if (sy == 0xFFFFFFFFu) {
            for (UINT x = 0; x < outW; x++) dstRow[x] = 0xFF000000u;
            continue;
        }
        const uint32_t* srcRow = (const uint32_t*)(srcData + sy * srcPitch);
        for (UINT x = 0; x < outW; x++) {
            UINT sx = xMap[x];
            if (sx == 0xFFFFFFFFu) {
                dstRow[x] = 0xFF000000u;
            } else {
                uint32_t px = srcRow[sx];
                dstRow[x] = srcIsRgba
                    ? ((px & 0xFF00FF00u) | ((px & 0x00FF0000u) >> 16) | ((px & 0x000000FFu) << 16))
                    : px;
            }
        }
    }
}

static bool ReadDesktopBgraBuffer(VideoPipeline& p, BYTE* dstBgra, UINT outW, UINT outH) {
    bool useGpuDownscale = false;
    if (p.gpuScaledBgra && (p.srcW != outW || p.srcH != outH || IsRgbaFormat(p.srcFormat)) &&
        EnsureVideoProcessorForCurrentSource(p, false)) {
        D3D11_VIDEO_PROCESSOR_STREAM stream = {};
        stream.Enable = TRUE;
        stream.pInputSurface = p.lastDesktopVpIn;
        if (SUCCEEDED(p.videoCtx->VideoProcessorBlt(p.vp, p.gpuScaledVpOut, 0, 1, &stream))) {
            useGpuDownscale = true;
        }
    }

    UINT readW = useGpuDownscale ? outW : p.srcW;
    UINT readH = useGpuDownscale ? outH : p.srcH;
    DXGI_FORMAT readFmt = useGpuDownscale ? DXGI_FORMAT_B8G8R8A8_UNORM : p.srcFormat;
    ID3D11Texture2D* readSrc = useGpuDownscale ? p.gpuScaledBgra : p.lastDesktopTex;
    if (!EnsureCpuStaging(p, readW, readH, readFmt)) return false;

    p.ctx->CopyResource(p.stagingTex, readSrc);

    D3D11_MAPPED_SUBRESOURCE mapped = {};
    HRESULT hr = p.ctx->Map(p.stagingTex, 0, D3D11_MAP_READ, 0, &mapped);
    if (FAILED(hr)) return false;

    bool directSame = (readW == outW && readH == outH);
    bool srcIsRgba = (!useGpuDownscale && IsRgbaFormat(p.srcFormat));
    if (!directSame) {
        EnsureCpuScaleMap(p);
    }
    CopyScaleBgra((const BYTE*)mapped.pData, mapped.RowPitch, dstBgra, outW, outH,
                  p.xMap, p.yMap, directSame, srcIsRgba);
    p.ctx->Unmap(p.stagingTex, 0);
    return true;
}

static HRESULT EncodeFrameSample(VideoPipeline& p, LONGLONG pts100ns, LONGLONG dur100ns) {
    IMFSample* sample = nullptr;
    IMFMediaBuffer* buffer = nullptr;
    HRESULT hr = S_OK;

    if (p.activeTier == TIER_GPU_NV12 || p.activeTier == TIER_GPU_RGB32) {
        bool nv12 = (p.activeTier == TIER_GPU_NV12);
        UINT idx = AcquireFreeRingSlot(p);
        ID3D11Texture2D* targetTex = p.gpuRing[idx];

        if (!nv12 && p.srcW == p.outW && p.srcH == p.outH && IsDirectBgraFormat(p.srcFormat)) {
            p.ctx->CopyResource(targetTex, p.lastDesktopTex);
        } else {
            if (!EnsureVideoProcessorForCurrentSource(p, nv12)) {
                return E_FAIL;
            }
            D3D11_VIDEO_PROCESSOR_STREAM stream = {};
            stream.Enable = TRUE;
            stream.pInputSurface = p.lastDesktopVpIn;
            hr = p.videoCtx->VideoProcessorBlt(p.vp, p.gpuVpOut[idx], 0, 1, &stream);
            if (FAILED(hr)) {
                return hr;
            }
        }

        hr = g_api.MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), targetTex, 0, FALSE, &buffer);
        if (FAILED(hr)) return hr;

        IMF2DBuffer* buf2d = nullptr;
        DWORD contigLen = 0;
        if (SUCCEEDED(buffer->QueryInterface(__uuidof(IMF2DBuffer), (void**)&buf2d))) {
            if (SUCCEEDED(buf2d->GetContiguousLength(&contigLen)) && contigLen > 0) {
                buffer->SetCurrentLength(contigLen);
            }
            SafeRelease(buf2d);
        } else {
            DWORD fallbackLen = nv12 ? (p.outW * p.outH * 3u / 2u) : (p.outW * p.outH * 4u);
            buffer->SetCurrentLength(fallbackLen);
        }
    } else {
        bool useGpuDownscale = false;
        if ((p.srcW != p.outW || p.srcH != p.outH || IsRgbaFormat(p.srcFormat)) &&
            p.gpuScaledBgra && EnsureVideoProcessorForCurrentSource(p, false)) {
            D3D11_VIDEO_PROCESSOR_STREAM stream = {};
            stream.Enable = TRUE;
            stream.pInputSurface = p.lastDesktopVpIn;
            if (SUCCEEDED(p.videoCtx->VideoProcessorBlt(p.vp, p.gpuScaledVpOut, 0, 1, &stream))) {
                useGpuDownscale = true;
            }
        }

        UINT readW = useGpuDownscale ? p.outW : p.srcW;
        UINT readH = useGpuDownscale ? p.outH : p.srcH;
        DXGI_FORMAT readFmt = useGpuDownscale ? DXGI_FORMAT_B8G8R8A8_UNORM : p.srcFormat;
        ID3D11Texture2D* readSrc = useGpuDownscale ? p.gpuScaledBgra : p.lastDesktopTex;
        if (!EnsureCpuStaging(p, readW, readH, readFmt)) return E_FAIL;

        p.ctx->CopyResource(p.stagingTex, readSrc);

        D3D11_MAPPED_SUBRESOURCE mapped = {};
        hr = p.ctx->Map(p.stagingTex, 0, D3D11_MAP_READ, 0, &mapped);
        if (FAILED(hr)) return hr;

        bool isNv12 = (p.activeTier == TIER_CPU_NV12_HW);
        DWORD bufBytes = isNv12 ? (p.outW * p.outH * 3u / 2u) : (p.outW * p.outH * 4u);

        hr = E_FAIL;
        if (g_api.MFCreateAlignedMemoryBuffer) {
            hr = g_api.MFCreateAlignedMemoryBuffer(bufBytes, 15, &buffer);
        }
        if (FAILED(hr)) {
            hr = g_api.MFCreateMemoryBuffer(bufBytes, &buffer);
        }

        if (SUCCEEDED(hr) && buffer) {
            BYTE* dstPtr = nullptr;
            hr = buffer->Lock(&dstPtr, nullptr, nullptr);
            if (SUCCEEDED(hr) && dstPtr) {
                bool directSame = (readW == p.outW && readH == p.outH);
                bool srcIsRgba = (!useGpuDownscale && IsRgbaFormat(p.srcFormat));
                if (!directSame) {
                    EnsureCpuScaleMap(p);
                }
                if (isNv12) {
                    ConvertBgraToNv12((const BYTE*)mapped.pData, mapped.RowPitch, readW, readH,
                                      dstPtr, p.outW, p.outH, p.xMap, p.yMap, directSame, srcIsRgba);
                } else {
                    CopyScaleBgra((const BYTE*)mapped.pData, mapped.RowPitch,
                                  dstPtr, p.outW, p.outH, p.xMap, p.yMap, directSame, srcIsRgba);
                }
                buffer->Unlock();
                buffer->SetCurrentLength(bufBytes);
            }
        }
        p.ctx->Unmap(p.stagingTex, 0);
        if (FAILED(hr)) {
            SafeRelease(buffer);
            return hr;
        }
    }

    hr = g_api.MFCreateSample(&sample);
    if (SUCCEEDED(hr) && sample) {
        hr = sample->AddBuffer(buffer);
        if (SUCCEEDED(hr)) hr = sample->SetSampleTime(pts100ns);
        if (SUCCEEDED(hr)) hr = sample->SetSampleDuration(dur100ns);
        if (SUCCEEDED(hr)) hr = p.writer->WriteSample(p.streamIndex, sample);
    }

    SafeRelease(sample);
    SafeRelease(buffer);
    return hr;
}

static void ReleasePipelineEncoder(VideoPipeline& p) {
    ReleaseVpResources(p);
    SafeRelease(p.writer);
    for (int i = 0; i < kRingSize; i++) {
        SafeRelease(p.gpuRing[i]);
        p.gpuRingBaseRefs[i] = 0;
    }
    SafeRelease(p.gpuScaledBgra);
    SafeRelease(p.stagingTex);
    p.stagingFmt = DXGI_FORMAT_UNKNOWN;
}

static bool OpenSinkWriterForTier(VideoPipeline& p, const wchar_t* targetPath, int tier, bool hwTransforms, int profileMode) {
    ReleasePipelineEncoder(p);
    DeleteFileW(targetPath);

    p.activeTier = tier;
    p.hardwareTransforms = hwTransforms;
    p.profileMode = profileMode;
    p.ringIdx = 0;

    bool isGpuTier = (tier == TIER_GPU_NV12 || tier == TIER_GPU_RGB32);
    bool isNv12 = (tier == TIER_GPU_NV12 || tier == TIER_CPU_NV12_HW);

    if (isGpuTier) {
        if (!p.dxgiMgr || !g_api.MFCreateDXGISurfaceBuffer) {
            return false;
        }
        if (isNv12) {
            if (!p.videoDev || !p.videoCtx) return false;
            UINT nv12Supp = 0;
            if (FAILED(p.device->CheckFormatSupport(DXGI_FORMAT_NV12, &nv12Supp)) ||
                (nv12Supp & (D3D11_FORMAT_SUPPORT_TEXTURE2D | D3D11_FORMAT_SUPPORT_RENDER_TARGET)) == 0) {
                LogMsg("Tier %s unsupported by D3D11 CheckFormatSupport (0x%08X)", TierName(tier, hwTransforms), nv12Supp);
                return false;
            }
        } else if ((p.srcW != p.outW || p.srcH != p.outH || !IsDirectBgraFormat(p.srcFormat)) && (!p.videoDev || !p.videoCtx)) {
            return false;
        }

        for (int i = 0; i < kRingSize; i++) {
            D3D11_TEXTURE2D_DESC td = {};
            td.Width = p.outW;
            td.Height = p.outH;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = isNv12 ? DXGI_FORMAT_NV12 : DXGI_FORMAT_B8G8R8A8_UNORM;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
            HRESULT hrTex = p.device->CreateTexture2D(&td, nullptr, &p.gpuRing[i]);
            if (FAILED(hrTex)) {
                td.BindFlags = D3D11_BIND_RENDER_TARGET;
                hrTex = p.device->CreateTexture2D(&td, nullptr, &p.gpuRing[i]);
            }
            if (FAILED(hrTex)) {
                LogMsg("Tier %s CreateTexture2D(ring[%d]) failed: 0x%08X", TierName(tier, hwTransforms), i, hrTex);
                ReleasePipelineEncoder(p);
                return false;
            }
        }
        RefreshGpuRingBaseRefs(p);
    } else if (p.videoDev && p.videoCtx && (p.srcW != p.outW || p.srcH != p.outH || IsRgbaFormat(p.srcFormat))) {
        D3D11_TEXTURE2D_DESC td = {};
        td.Width = p.outW;
        td.Height = p.outH;
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.BindFlags = D3D11_BIND_RENDER_TARGET;
        p.device->CreateTexture2D(&td, nullptr, &p.gpuScaledBgra);
    }

    IMFAttributes* attrs = nullptr;
    HRESULT hr = g_api.MFCreateAttributes(&attrs, 4);
    if (FAILED(hr) || !attrs) {
        ReleasePipelineEncoder(p);
        return false;
    }

    attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, hwTransforms ? TRUE : FALSE);
    attrs->SetGUID(MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType_MPEG4);
    if (isGpuTier && p.dxgiMgr) {
        attrs->SetUnknown(MF_SINK_WRITER_D3D_MANAGER, p.dxgiMgr);
    }

    hr = g_api.MFCreateSinkWriterFromURL(targetPath, nullptr, attrs, &p.writer);
    SafeRelease(attrs);
    if (FAILED(hr) || !p.writer) {
        LogMsg("Tier %s (%s) MFCreateSinkWriterFromURL failed: 0x%08X",
               TierName(tier, hwTransforms), ProfileName(profileMode), hr);
        ReleasePipelineEncoder(p);
        return false;
    }

    IMFMediaType* outType = nullptr;
    hr = CreateH264OutputMediaType(p.outW, p.outH, p.fps, p.bitrate, profileMode, &outType);
    if (SUCCEEDED(hr) && outType) {
        hr = p.writer->AddStream(outType, &p.streamIndex);
        SafeRelease(outType);
    }
    if (FAILED(hr)) {
        LogMsg("Tier %s (%s) AddStream failed: 0x%08X", TierName(tier, hwTransforms), ProfileName(profileMode), hr);
        ReleasePipelineEncoder(p);
        return false;
    }

    IMFMediaType* inType = nullptr;
    GUID inSubtype = isNv12 ? MFVideoFormat_NV12 : MFVideoFormat_RGB32;
    UINT stride = isNv12 ? p.outW : (p.outW * 4u);
    hr = CreateUncompressedInputMediaType(inSubtype, p.outW, p.outH, p.fps, stride, &inType);
    if (SUCCEEDED(hr) && inType) {
        hr = p.writer->SetInputMediaType(p.streamIndex, inType, nullptr);
        SafeRelease(inType);
    }
    if (FAILED(hr)) {
        LogMsg("Tier %s (%s) SetInputMediaType failed: 0x%08X", TierName(tier, hwTransforms), ProfileName(profileMode), hr);
        ReleasePipelineEncoder(p);
        return false;
    }

    hr = p.writer->BeginWriting();
    if (FAILED(hr)) {
        LogMsg("Tier %s (%s) BeginWriting failed: 0x%08X", TierName(tier, hwTransforms), ProfileName(profileMode), hr);
        ReleasePipelineEncoder(p);
        return false;
    }

    return true;
}

static bool TryProbeAndOpenTier(VideoPipeline& p, const wchar_t* outPath, int tier, bool hwTransforms, int profileMode) {
    wchar_t probePath[640] = {};
    _snwprintf_s(probePath, _TRUNCATE, L"%s.probe.mp4", outPath);

    if (!OpenSinkWriterForTier(p, probePath, tier, hwTransforms, profileMode)) {
        DeleteFileW(probePath);
        return false;
    }

    LONGLONG dur100ns = 10000000LL / (LONGLONG)p.fps;
    if (dur100ns < 10000LL) dur100ns = 10000LL;

    HRESULT hrSample = S_OK;
    for (int i = 0; i < 6; i++) {
        hrSample = EncodeFrameSample(p, (LONGLONG)i * dur100ns, dur100ns);
        if (FAILED(hrSample)) {
            LogMsg("Probe %s (%s, %u FPS) WriteSample[%d] failed: 0x%08X",
                   TierName(tier, hwTransforms), ProfileName(profileMode), p.fps, i, hrSample);
            break;
        }
        Sleep(8);
    }

    if (FAILED(hrSample)) {
        ReleasePipelineEncoder(p);
        DeleteFileW(probePath);
        return false;
    }

    MF_SINK_WRITER_STATISTICS stats = {};
    stats.cb = sizeof(stats);
    HRESULT hrStat = p.writer->GetStatistics(p.streamIndex, &stats);
    HRESULT hrFin = p.writer->Finalize();
    ReleasePipelineEncoder(p); // Must close probe file handle BEFORE checking file size!

    uint64_t probeBytes = GetFileSizeW64(probePath);
    DeleteFileW(probePath);

    if (FAILED(hrFin) || probeBytes <= 512) {
        LogMsg("Probe %s (%s, %u FPS) failed: hrFin=0x%08X bytes=%llu enc=%llu (statHr=0x%08X)",
               TierName(tier, hwTransforms), ProfileName(profileMode), p.fps,
               hrFin, (unsigned long long)probeBytes,
               SUCCEEDED(hrStat) ? (unsigned long long)stats.qwNumSamplesEncoded : 0ULL, hrStat);
        return false;
    }

    LogMsg("Probe %s (%s, %u FPS) PASSED: bytes=%llu received=%llu encoded=%llu",
           TierName(tier, hwTransforms), ProfileName(profileMode), p.fps,
           (unsigned long long)probeBytes,
           SUCCEEDED(hrStat) ? (unsigned long long)stats.qwNumSamplesReceived : 0ULL,
           SUCCEEDED(hrStat) ? (unsigned long long)stats.qwNumSamplesEncoded : 0ULL);

    // Re-open on real output file using the verified configuration and encode initial Frame 0.
    if (!OpenSinkWriterForTier(p, outPath, tier, hwTransforms, profileMode)) {
        DeleteFileW(outPath);
        return false;
    }

    HRESULT hrFrame0 = EncodeFrameSample(p, 0, dur100ns);
    if (FAILED(hrFrame0)) {
        LogMsg("Real Frame0 %s failed after probe: 0x%08X", TierName(tier, hwTransforms), hrFrame0);
        ReleasePipelineEncoder(p);
        DeleteFileW(outPath);
        return false;
    }

    LogMsg("Selected active encoder tier: %s (%ux%u @ %u FPS, %u bps, profile=%s)",
           TierName(tier, hwTransforms), p.outW, p.outH, p.fps, p.bitrate, ProfileName(profileMode));
    return true;
}

static bool SelectWorkingEncoderTier(VideoPipeline& p, const wchar_t* outPath, int resPreset, UINT requestedFps) {
    struct Candidate { int tier; bool hw; int prof; };
    const Candidate hwCandidates[] = {
        { TIER_GPU_NV12,    true, 0 },
        { TIER_GPU_RGB32,   true, 0 },
        { TIER_CPU_NV12_HW, true, 0 },
        { TIER_CPU_NV12_HW, true, 1 },
        { TIER_CPU_RGB32,   true, 0 },
        { TIER_GPU_NV12,    true, 1 },
    };

    // Pass 1: Hardware encoders at requested FPS
    p.fps = requestedFps;
    for (size_t i = 0; i < sizeof(hwCandidates) / sizeof(hwCandidates[0]); i++) {
        if (TryProbeAndOpenTier(p, outPath, hwCandidates[i].tier, hwCandidates[i].hw, hwCandidates[i].prof)) {
            return true;
        }
    }

    // Pass 2: Hardware encoders capped at 30 FPS (if user requested > 30 FPS)
    if (requestedFps > 30u) {
        LogMsg("Retrying HW H.264 tiers at 30 FPS cap...");
        p.fps = 30u;
        for (size_t i = 0; i < sizeof(hwCandidates) / sizeof(hwCandidates[0]); i++) {
            if (TryProbeAndOpenTier(p, outPath, hwCandidates[i].tier, hwCandidates[i].hw, hwCandidates[i].prof)) {
                return true;
            }
        }
    }

    // Pass 3: If height/width wasn't strictly divisible by 16 (e.g. 1080), align strictly to 16 and retry HW
    if ((p.outW % 16u) != 0 || (p.outH % 16u) != 0) {
        ComputeTargetDimensions(p.srcW, p.srcH, resPreset, true, &p.outW, &p.outH);
        LogMsg("Retrying HW H.264 with strict-16 dimensions: %ux%u", p.outW, p.outH);
        p.fps = (requestedFps > 30u) ? 30u : requestedFps;
        for (size_t i = 0; i < sizeof(hwCandidates) / sizeof(hwCandidates[0]); i++) {
            if (TryProbeAndOpenTier(p, outPath, hwCandidates[i].tier, hwCandidates[i].hw, hwCandidates[i].prof)) {
                return true;
            }
        }
    }

    // Pass 4: Software H.264 MFT fallback
    p.fps = (requestedFps > 30u) ? 30u : requestedFps;
    const Candidate swCandidates[] = {
        { TIER_CPU_NV12_HW, false, 0 },
        { TIER_CPU_RGB32,   false, 0 },
    };
    for (size_t i = 0; i < sizeof(swCandidates) / sizeof(swCandidates[0]); i++) {
        if (TryProbeAndOpenTier(p, outPath, swCandidates[i].tier, swCandidates[i].hw, swCandidates[i].prof)) {
            return true;
        }
    }

    return false;
}

static void WriteStatusFile(const wchar_t* statusPath, const VideoPipeline& p, const char* mode,
                            uint64_t frames, uint64_t visualFrames, double fpsMeasured,
                            uint64_t bytes, double elapsedMs) {
    if (!statusPath || !statusPath[0]) return;
    char buf[640] = {};
    int n = _snprintf_s(
        buf, _TRUNCATE,
        "state=recording\n"
        "mode=%s\n"
        "tier=%d\n"
        "tier_name=%s\n"
        "width=%u\n"
        "height=%u\n"
        "target_fps=%u\n"
        "frames=%llu\n"
        "visual_frames=%llu\n"
        "fps=%.2f\n"
        "bytes=%llu\n"
        "elapsed_ms=%.0f\n",
        mode ? mode : "mp4",
        p.activeTier,
        TierName(p.activeTier, p.hardwareTransforms),
        p.outW,
        p.outH,
        p.fps,
        (unsigned long long)frames,
        (unsigned long long)visualFrames,
        fpsMeasured,
        (unsigned long long)bytes,
        elapsedMs);
    if (n > 0) {
        WriteAllBytesAtomicW(statusPath, buf, (DWORD)n);
    }
}

static void WriteDoneFile(const wchar_t* donePath, int ok, const char* mode, uint64_t frames, double fpsMeasured,
                          UINT outW, UINT outH, int tier, bool hw, uint64_t bytes, const char* msg) {
    if (!donePath || !donePath[0]) return;
    char buf[768] = {};
    int n = _snprintf_s(
        buf, _TRUNCATE,
        "ok=%d\n"
        "mode=%s\n"
        "frames=%llu\n"
        "fps=%.2f\n"
        "width=%u\n"
        "height=%u\n"
        "tier=%d\n"
        "tier_name=%s\n"
        "bytes=%llu\n"
        "message=%s\n",
        ok,
        mode ? mode : "mp4",
        (unsigned long long)frames,
        fpsMeasured,
        outW,
        outH,
        tier,
        TierName(tier, hw),
        (unsigned long long)bytes,
        msg ? msg : "");
    if (n > 0) {
        WriteAllBytesAtomicW(donePath, buf, (DWORD)n);
    }
}

static bool RunWicJpegFallbackLoop(VideoPipeline& p, const CaptureOptions& opts) {
    if (!opts.framesDir[0]) {
        LogMsg("WIC JPEG fallback skipped: no framesDir");
        return false;
    }

    IWICImagingFactory* wic = nullptr;
    HRESULT hr = CoCreateInstance(kCLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
                                  __uuidof(IWICImagingFactory), (void**)&wic);
    if (FAILED(hr) || !wic) {
        LogMsg("CoCreateInstance(WICImagingFactory) failed: 0x%08X", hr);
        return false;
    }

    UINT capW = p.outW;
    UINT capH = p.outH;
    UINT fpsCap = (opts.targetFps > 30u) ? 30u : opts.targetFps;
    if (fpsCap < 1u) fpsCap = 1u;
    p.activeTier = TIER_WIC_JPEG;
    p.hardwareTransforms = (p.videoDev != nullptr);
    p.fps = fpsCap;
    p.outW = capW;
    p.outH = capH;

    if (p.videoDev && p.videoCtx && (p.srcW != capW || p.srcH != capH || IsRgbaFormat(p.srcFormat))) {
        D3D11_TEXTURE2D_DESC td = {};
        td.Width = capW;
        td.Height = capH;
        td.MipLevels = 1;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.BindFlags = D3D11_BIND_RENDER_TARGET;
        p.device->CreateTexture2D(&td, nullptr, &p.gpuScaledBgra);
    }

    size_t bgraBytes = (size_t)capW * (size_t)capH * 4u;
    BYTE* bgraBuf = (BYTE*)malloc(bgraBytes);
    if (!bgraBuf) {
        SafeRelease(wic);
        return false;
    }

    wchar_t framesLogPath[640] = {};
    _snwprintf_s(framesLogPath, _TRUNCATE, L"%s\\frames.log", opts.framesDir);
    HANDLE hFramesLog = CreateFileW(framesLogPath, GENERIC_WRITE,
                                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                    nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);

    LogMsg("Fallback active: persistent DXGI->WIC JPEG (%ux%u @ %u FPS max -> %S)",
           capW, capH, fpsCap, opts.framesDir);

    LARGE_INTEGER loopStartQpc = {};
    QueryPerformanceCounter(&loopStartQpc);
    LONGLONG qpcPerFrame = g_qpcFreq.QuadPart / (LONGLONG)fpsCap;
    if (qpcPerFrame < 1) qpcPerFrame = 1;
    LONGLONG nextTickQpc = loopStartQpc.QuadPart;
    LARGE_INTEGER lastStatusQpc = loopStartQpc;
    LONGLONG statusPeriodQpc = (g_qpcFreq.QuadPart * 35) / 100;

    RollingFpsTracker fpsTracker;
    fpsTracker.Reset();

    uint64_t savedFrames = 0;
    uint64_t visualFrames = p.hasDesktopFrame ? 1 : 0;
    uint64_t totalBytes = 0;
    int consecutiveDuplErrors = 0;

    while (savedFrames < 5000) {
        if (FileExistsW(opts.stopFlagPath)) {
            LogMsg("Stop flag detected in JPEG fallback loop.");
            break;
        }

        LARGE_INTEGER now = {};
        QueryPerformanceCounter(&now);
        double elapsedSec = (double)(now.QuadPart - loopStartQpc.QuadPart) / (double)g_qpcFreq.QuadPart;
        if (opts.maxSeconds > 0 && elapsedSec >= (double)opts.maxSeconds) {
            LogMsg("Max duration reached in JPEG fallback (%d sec).", opts.maxSeconds);
            break;
        }

        UINT waitMs = 1;
        if (now.QuadPart < nextTickQpc) {
            double remMs = (double)(nextTickQpc - now.QuadPart) * 1000.0 / (double)g_qpcFreq.QuadPart;
            if (remMs > 16.0) waitMs = 16;
            else if (remMs >= 2.0) waitMs = (UINT)(remMs - 1.0);
        }

        int acq = TryAcquireFrame(p, waitMs, nullptr);
        if (acq == 1) {
            visualFrames++;
            consecutiveDuplErrors = 0;
        } else if (acq < 0) {
            consecutiveDuplErrors++;
            if (consecutiveDuplErrors == 1 || (consecutiveDuplErrors % 10) == 0) {
                LogMsg("DXGI reinitializing duplication in JPEG mode (attempt %d)", consecutiveDuplErrors);
            }
            if (!InitDuplication(p)) {
                Sleep(15);
            }
        } else {
            consecutiveDuplErrors = 0;
        }

        QueryPerformanceCounter(&now);
        if (now.QuadPart >= nextTickQpc) {
            if (ReadDesktopBgraBuffer(p, bgraBuf, capW, capH)) {
                uint64_t nextIdx = savedFrames + 1;
                wchar_t jpgPath[640] = {};
                _snwprintf_s(jpgPath, _TRUNCATE, L"%s\\f_%05llu.jpg", opts.framesDir, (unsigned long long)nextIdx);

                IWICStream* stream = nullptr;
                IWICBitmapEncoder* encoder = nullptr;
                IWICBitmapFrameEncode* frameEnc = nullptr;
                IPropertyBag2* propBag = nullptr;

                HRESULT hj = wic->CreateStream(&stream);
                if (SUCCEEDED(hj) && stream) {
                    hj = stream->InitializeFromFilename(jpgPath, GENERIC_WRITE);
                }
                if (SUCCEEDED(hj)) {
                    hj = wic->CreateEncoder(kGUID_ContainerFormatJpeg, nullptr, &encoder);
                }
                if (SUCCEEDED(hj) && encoder) {
                    hj = encoder->Initialize(stream, WICBitmapEncoderNoCache);
                }
                if (SUCCEEDED(hj) && encoder) {
                    hj = encoder->CreateNewFrame(&frameEnc, &propBag);
                }
                if (SUCCEEDED(hj) && frameEnc) {
                    if (propBag) {
                        PROPBAG2 opt = {};
                        opt.pstrName = const_cast<LPOLESTR>(L"ImageQuality");
                        VARIANT var = {};
                        var.vt = VT_R4;
                        var.fltVal = 0.82f;
                        propBag->Write(1, &opt, &var);
                    }
                    hj = frameEnc->Initialize(propBag);
                }
                if (SUCCEEDED(hj) && frameEnc) {
                    hj = frameEnc->SetSize(capW, capH);
                }
                if (SUCCEEDED(hj) && frameEnc) {
                    WICPixelFormatGUID pf = kGUID_WICPixelFormat32bppBGRA;
                    hj = frameEnc->SetPixelFormat(&pf);
                }
                if (SUCCEEDED(hj) && frameEnc) {
                    hj = frameEnc->WritePixels(capH, capW * 4u, (UINT)bgraBytes, bgraBuf);
                }
                if (SUCCEEDED(hj) && frameEnc) {
                    hj = frameEnc->Commit();
                }
                if (SUCCEEDED(hj) && encoder) {
                    hj = encoder->Commit();
                }

                SafeRelease(propBag);
                SafeRelease(frameEnc);
                SafeRelease(encoder);
                SafeRelease(stream);

                if (SUCCEEDED(hj)) {
                    savedFrames = nextIdx;
                    QueryPerformanceCounter(&now);
                    fpsTracker.Push(now.QuadPart);
                    totalBytes += GetFileSizeW64(jpgPath);

                    if (hFramesLog != INVALID_HANDLE_VALUE) {
                        SYSTEMTIME st = {};
                        GetLocalTime(&st);
                        char logLine[64] = {};
                        int ln = _snprintf_s(logLine, _TRUNCATE, "%05llu %02u:%02u:%02u.%02u\r\n",
                                             (unsigned long long)savedFrames,
                                             (UINT)st.wHour, (UINT)st.wMinute, (UINT)st.wSecond, (UINT)(st.wMilliseconds / 10));
                        if (ln > 0) {
                            DWORD wr = 0;
                            WriteFile(hFramesLog, logLine, (DWORD)ln, &wr, nullptr);
                        }
                    }
                } else {
                    LogMsg("WIC JPEG write failed at frame %llu: 0x%08X", (unsigned long long)nextIdx, hj);
                    DeleteFileW(jpgPath);
                }
            }

            nextTickQpc += qpcPerFrame;
            if (now.QuadPart - nextTickQpc > qpcPerFrame * 4) {
                nextTickQpc = now.QuadPart + qpcPerFrame;
            }
        }

        if ((now.QuadPart - lastStatusQpc.QuadPart) >= statusPeriodQpc || savedFrames == 1) {
            lastStatusQpc = now;
            double realSec = (double)(now.QuadPart - loopStartQpc.QuadPart) / (double)g_qpcFreq.QuadPart;
            double fpsMeasured = fpsTracker.ComputeFps(savedFrames, realSec);
            WriteStatusFile(opts.statusPath, p, "jpeg", savedFrames, visualFrames, fpsMeasured,
                            totalBytes, realSec * 1000.0);
        }
    }

    if (hFramesLog != INVALID_HANDLE_VALUE) {
        FlushFileBuffers(hFramesLog);
        CloseHandle(hFramesLog);
    }
    free(bgraBuf);
    SafeRelease(wic);

    LARGE_INTEGER endQpc = {};
    QueryPerformanceCounter(&endQpc);
    double totalSec = (double)(endQpc.QuadPart - loopStartQpc.QuadPart) / (double)g_qpcFreq.QuadPart;
    double finalFps = (totalSec > 0.05) ? ((double)savedFrames / totalSec) : 0.0;

    ReleasePipelineEncoder(p);
    SafeRelease(p.dupl);
    SafeRelease(p.lastDesktopTex);
    SafeRelease(p.videoCtx);
    SafeRelease(p.videoDev);
    SafeRelease(p.dxgiMgr);
    SafeRelease(p.ctx);
    SafeRelease(p.device);
    free(p.xMap);
    p.xMap = nullptr;
    free(p.yMap);
    p.yMap = nullptr;

    int ok = (savedFrames > 0) ? 1 : 0;
    LogMsg("JPEG fallback finished: frames=%llu visual=%llu duration=%.2fs avg_fps=%.2f bytes=%llu",
           (unsigned long long)savedFrames, (unsigned long long)visualFrames,
           totalSec, finalFps, (unsigned long long)totalBytes);

    WriteDoneFile(opts.doneFlagPath, ok, "jpeg", savedFrames, finalFps, capW, capH,
                  TIER_WIC_JPEG, p.hardwareTransforms, totalBytes,
                  ok ? "ok" : "JPEG fallback captured 0 frames");
    return ok != 0;
}

static void TrimAsciiInPlace(char* s) {
    if (!s) return;
    size_t len = strlen(s);
    while (len > 0 && (s[len - 1] == '\r' || s[len - 1] == '\n' || s[len - 1] == ' ' || s[len - 1] == '\t')) {
        s[--len] = '\0';
    }
    char* start = s;
    while (*start == ' ' || *start == '\t') start++;
    if (start != s) memmove(s, start, strlen(start) + 1);
}

static bool LoadCaptureConfigFile(const wchar_t* configPath, CaptureOptions& opts) {
    if (!configPath || !configPath[0]) return false;
    HANDLE h = CreateFileW(configPath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;

    char buf[8192] = {};
    DWORD read = 0;
    BOOL ok = ReadFile(h, buf, sizeof(buf) - 1, &read, nullptr);
    CloseHandle(h);
    if (!ok || read == 0) return false;
    buf[read] = '\0';

    char* p = buf;
    if (read >= 3 && (unsigned char)p[0] == 0xEF && (unsigned char)p[1] == 0xBB && (unsigned char)p[2] == 0xBF) {
        p += 3;
    }

    char* ctx = nullptr;
    char* line = strtok_s(p, "\r\n", &ctx);
    while (line) {
        TrimAsciiInPlace(line);
        if (line[0] != '\0' && line[0] != '#' && line[0] != ';') {
            char* eq = strchr(line, '=');
            if (eq) {
                *eq = '\0';
                char* key = line;
                char* val = eq + 1;
                TrimAsciiInPlace(key);
                TrimAsciiInPlace(val);

                wchar_t wval[512] = {};
                MultiByteToWideChar(CP_UTF8, 0, val, -1, wval, (int)(sizeof(wval) / sizeof(wval[0])));

                if (_stricmp(key, "out") == 0) CopyWStr(opts.outPath, 512, wval);
                else if (_stricmp(key, "status") == 0) CopyWStr(opts.statusPath, 512, wval);
                else if (_stricmp(key, "stop") == 0) CopyWStr(opts.stopFlagPath, 512, wval);
                else if (_stricmp(key, "done") == 0) CopyWStr(opts.doneFlagPath, 512, wval);
                else if (_stricmp(key, "log") == 0) CopyWStr(opts.logPath, 512, wval);
                else if (_stricmp(key, "detach_status") == 0) CopyWStr(opts.detachStatusPath, 512, wval);
                else if (_stricmp(key, "frames_dir") == 0) CopyWStr(opts.framesDir, 512, wval);
                else if (_stricmp(key, "res") == 0) opts.resPreset = atoi(val);
                else if (_stricmp(key, "fps") == 0) opts.targetFps = (UINT)atoi(val);
                else if (_stricmp(key, "bitrate") == 0) opts.bitrateBps = (UINT)atoi(val);
                else if (_stricmp(key, "maxsec") == 0) opts.maxSeconds = atoi(val);
                else if (_stricmp(key, "speed") == 0) opts.speed = atof(val);
            }
        }
        line = strtok_s(nullptr, "\r\n", &ctx);
    }
    return true;
}

static void ParseCaptureOptions(int argc, wchar_t* argv[], CaptureOptions& opts) {
    memset(&opts, 0, sizeof(opts));
    opts.resPreset = 2;
    opts.targetFps = 60;
    opts.bitrateBps = 12000000;
    opts.maxSeconds = 0;
    opts.speed = 1.0;
    opts.detach = false;

    for (int i = 1; i < argc; i++) {
        if (wcscmp(argv[i], L"--config") == 0 && i + 1 < argc) {
            CopyWStr(opts.configPath, 512, argv[++i]);
            LoadCaptureConfigFile(opts.configPath, opts);
        }
    }

    for (int i = 1; i < argc; i++) {
        if (wcscmp(argv[i], L"--detach") == 0) {
            opts.detach = true;
            continue;
        }
        if (i + 1 >= argc) break;
        if (wcscmp(argv[i], L"--config") == 0) { ++i; }
        else if (wcscmp(argv[i], L"--out") == 0) CopyWStr(opts.outPath, 512, argv[++i]);
        else if (wcscmp(argv[i], L"--status") == 0) CopyWStr(opts.statusPath, 512, argv[++i]);
        else if (wcscmp(argv[i], L"--stop") == 0) CopyWStr(opts.stopFlagPath, 512, argv[++i]);
        else if (wcscmp(argv[i], L"--done") == 0) CopyWStr(opts.doneFlagPath, 512, argv[++i]);
        else if (wcscmp(argv[i], L"--log") == 0) CopyWStr(opts.logPath, 512, argv[++i]);
        else if (wcscmp(argv[i], L"--detach-status") == 0) CopyWStr(opts.detachStatusPath, 512, argv[++i]);
        else if (wcscmp(argv[i], L"--frames-dir") == 0) CopyWStr(opts.framesDir, 512, argv[++i]);
        else if (wcscmp(argv[i], L"--res") == 0) opts.resPreset = _wtoi(argv[++i]);
        else if (wcscmp(argv[i], L"--fps") == 0) opts.targetFps = (UINT)_wtoi(argv[++i]);
        else if (wcscmp(argv[i], L"--bitrate") == 0) opts.bitrateBps = (UINT)_wtoi(argv[++i]);
        else if (wcscmp(argv[i], L"--maxsec") == 0) opts.maxSeconds = _wtoi(argv[++i]);
        else if (wcscmp(argv[i], L"--speed") == 0) opts.speed = _wtof(argv[++i]);
    }

    if (!opts.framesDir[0] && opts.outPath[0]) {
        CopyWStr(opts.framesDir, 512, opts.outPath);
        wchar_t* slash = wcsrchr(opts.framesDir, L'\\');
        if (!slash) slash = wcsrchr(opts.framesDir, L'/');
        if (slash) *slash = L'\0';
        else opts.framesDir[0] = L'\0';
    }

    if (opts.targetFps < 1u) opts.targetFps = 1u;
    if (opts.targetFps > 60u) opts.targetFps = 60u;
    if (opts.bitrateBps < 500000u) opts.bitrateBps = 500000u;
    if (opts.bitrateBps > 50000000u) opts.bitrateBps = 50000000u;
    if (opts.speed < 0.25 || opts.speed > 8.0) opts.speed = 1.0;
}

static int RunCaptureMode(const CaptureOptions& opts) {
    InitLog(opts.logPath);
    LogMsg("LumiaCaptureEngine v1.0.5 starting: res=%d fps=%u bitrate=%u maxsec=%d speed=%.2f",
           opts.resPreset, opts.targetFps, opts.bitrateBps, opts.maxSeconds, opts.speed);

    if (!opts.outPath[0]) {
        LogMsg("Missing --out path");
        WriteDoneFile(opts.doneFlagPath, 0, "mp4", 0, 0.0, 0, 0, 0, false, 0, "Missing --out path");
        CloseLog();
        return 1;
    }

    if (!LoadApis()) {
        WriteDoneFile(opts.doneFlagPath, 0, "mp4", 0, 0.0, 0, 0, 0, false, 0, "Failed to load D3D11/MediaFoundation DLLs");
        CloseLog();
        return 2;
    }

    HRESULT hrCom = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    HRESULT hrMf = g_api.MFStartup(MF_VERSION, MFSTARTUP_LITE);
    if (FAILED(hrMf)) {
        LogMsg("MFStartup failed: 0x%08X", hrMf);
        WriteDoneFile(opts.doneFlagPath, 0, "mp4", 0, 0.0, 0, 0, 0, false, 0, "MFStartup failed");
        if (SUCCEEDED(hrCom)) CoUninitialize();
        CloseLog();
        return 3;
    }

    VideoPipeline pipe = {};
    pipe.fps = opts.targetFps;
    pipe.bitrate = opts.bitrateBps;

    const D3D_FEATURE_LEVEL levels[] = {
        D3D_FEATURE_LEVEL_11_1,
        D3D_FEATURE_LEVEL_11_0,
        D3D_FEATURE_LEVEL_10_1,
        D3D_FEATURE_LEVEL_10_0,
        D3D_FEATURE_LEVEL_9_3,
        D3D_FEATURE_LEVEL_9_1
    };
    D3D_FEATURE_LEVEL chosenLevel = D3D_FEATURE_LEVEL_9_1;

    HRESULT hrD3d = g_api.D3D11CreateDevice(
        nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
        levels, (UINT)(sizeof(levels) / sizeof(levels[0])), D3D11_SDK_VERSION,
        &pipe.device, &chosenLevel, &pipe.ctx);

    if (FAILED(hrD3d)) {
        LogMsg("D3D11CreateDevice(VIDEO_SUPPORT) failed: 0x%08X, retrying without VIDEO_SUPPORT", hrD3d);
        hrD3d = g_api.D3D11CreateDevice(
            nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels, (UINT)(sizeof(levels) / sizeof(levels[0])), D3D11_SDK_VERSION,
            &pipe.device, &chosenLevel, &pipe.ctx);
    }

    if (FAILED(hrD3d) || !pipe.device || !pipe.ctx) {
        LogMsg("D3D11CreateDevice failed: 0x%08X", hrD3d);
        WriteDoneFile(opts.doneFlagPath, 0, "mp4", 0, 0.0, 0, 0, 0, false, 0, "D3D11CreateDevice failed");
        g_api.MFShutdown();
        if (SUCCEEDED(hrCom)) CoUninitialize();
        CloseLog();
        return 4;
    }

    LogMsg("D3D11 Device ready (FeatureLevel=0x%X)", (UINT)chosenLevel);

    ID3D10Multithread* mt = nullptr;
    if (SUCCEEDED(pipe.device->QueryInterface(__uuidof(ID3D10Multithread), (void**)&mt))) {
        mt->SetMultithreadProtected(TRUE);
        SafeRelease(mt);
    }

    if (g_api.MFCreateDXGIDeviceManager) {
        if (SUCCEEDED(g_api.MFCreateDXGIDeviceManager(&pipe.resetToken, &pipe.dxgiMgr))) {
            pipe.dxgiMgr->ResetDevice(pipe.device, pipe.resetToken);
        }
    }

    pipe.device->QueryInterface(__uuidof(ID3D11VideoDevice), (void**)&pipe.videoDev);
    pipe.ctx->QueryInterface(__uuidof(ID3D11VideoContext), (void**)&pipe.videoCtx);
    LogMsg("VideoDevice=%p VideoContext=%p DxgiMgr=%p", pipe.videoDev, pipe.videoCtx, pipe.dxgiMgr);

    if (!InitDuplication(pipe)) {
        WriteDoneFile(opts.doneFlagPath, 0, "mp4", 0, 0.0, 0, 0, 0, false, 0, "IDXGIOutput1::DuplicateOutput failed");
        ReleasePipelineEncoder(pipe);
        SafeRelease(pipe.videoCtx);
        SafeRelease(pipe.videoDev);
        SafeRelease(pipe.dxgiMgr);
        SafeRelease(pipe.ctx);
        SafeRelease(pipe.device);
        g_api.MFShutdown();
        if (SUCCEEDED(hrCom)) CoUninitialize();
        CloseLog();
        return 5;
    }

    // Acquire initial Frame 0 to discover screen resolution and populate lastDesktopTex.
    bool gotFirstFrame = false;
    for (int attempt = 0; attempt < 40; attempt++) {
        if (FileExistsW(opts.stopFlagPath)) break;
        int r = TryAcquireFrame(pipe, 50, nullptr);
        if (pipe.lastDesktopTex && pipe.srcW > 0 && pipe.srcH > 0) {
            gotFirstFrame = true;
            break;
        }
        if (r < 0) {
            Sleep(50);
            InitDuplication(pipe);
        }
    }

    // If screen stayed completely static with zero DWM presents for 2s, fall back to DXGI_OUTDUPL_DESC dimensions.
    if (!gotFirstFrame && pipe.dupl && !FileExistsW(opts.stopFlagPath)) {
        DXGI_OUTDUPL_DESC dd = {};
        pipe.dupl->GetDesc(&dd);
        if (dd.ModeDesc.Width > 0 && dd.ModeDesc.Height > 0) {
            DXGI_FORMAT fmt = dd.ModeDesc.Format != DXGI_FORMAT_UNKNOWN ? dd.ModeDesc.Format : DXGI_FORMAT_B8G8R8A8_UNORM;
            if (EnsureDesktopTex(pipe, dd.ModeDesc.Width, dd.ModeDesc.Height, fmt)) {
                LogMsg("Static initial desktop: initialized %ux%u fmt=%u from DXGI_OUTDUPL_DESC",
                       pipe.srcW, pipe.srcH, (UINT)pipe.srcFormat);
                gotFirstFrame = true;
            }
        }
    }

    if (!gotFirstFrame) {
        LogMsg("Failed to acquire initial frame from Desktop Duplication");
        WriteDoneFile(opts.doneFlagPath, 0, "mp4", 0, 0.0, 0, 0, 0, false, 0, "No frame acquired from DXGI");
        SafeRelease(pipe.dupl);
        SafeRelease(pipe.lastDesktopTex);
        ReleasePipelineEncoder(pipe);
        SafeRelease(pipe.videoCtx);
        SafeRelease(pipe.videoDev);
        SafeRelease(pipe.dxgiMgr);
        SafeRelease(pipe.ctx);
        SafeRelease(pipe.device);
        g_api.MFShutdown();
        if (SUCCEEDED(hrCom)) CoUninitialize();
        CloseLog();
        return 6;
    }

    ComputeTargetDimensions(pipe.srcW, pipe.srcH, opts.resPreset, false, &pipe.outW, &pipe.outH);
    LogMsg("Desktop source=%ux%u fmt=%u -> Target output=%ux%u",
           pipe.srcW, pipe.srcH, (UINT)pipe.srcFormat, pipe.outW, pipe.outH);

    if (!SelectWorkingEncoderTier(pipe, opts.outPath, opts.resPreset, opts.targetFps)) {
        LogMsg("All MediaFoundation H.264 encoder tiers failed probe! Engaging built-in DXGI->WIC JPEG stream.");
        bool jpegOk = RunWicJpegFallbackLoop(pipe, opts);
        g_api.MFShutdown();
        if (SUCCEEDED(hrCom)) CoUninitialize();
        CloseLog();
        return jpegOk ? 0 : 7;
    }

    uint64_t encodedFrames = 1;
    uint64_t visualFrames = pipe.hasDesktopFrame ? 1 : 0;

    LARGE_INTEGER loopStartQpc = {};
    QueryPerformanceCounter(&loopStartQpc);

    LONGLONG qpcPerFrame = g_qpcFreq.QuadPart / (LONGLONG)pipe.fps;
    if (qpcPerFrame < 1) qpcPerFrame = 1;
    LONGLONG nextTickQpc = loopStartQpc.QuadPart + qpcPerFrame;
    LONGLONG frameInterval100ns = 10000000LL / (LONGLONG)pipe.fps;
    LONGLONG encDuration100ns = (LONGLONG)((double)frameInterval100ns / opts.speed);
    if (encDuration100ns < 10000LL) encDuration100ns = 10000LL;
    LONGLONG lastPts100ns = 0;

    RollingFpsTracker fpsTracker;
    fpsTracker.Reset();
    fpsTracker.Push(loopStartQpc.QuadPart);

    LARGE_INTEGER lastStatusQpc = loopStartQpc;
    LONGLONG statusPeriodQpc = (g_qpcFreq.QuadPart * 35) / 100;

    WriteStatusFile(opts.statusPath, pipe, "mp4", encodedFrames, visualFrames, (double)pipe.fps,
                    GetFileSizeW64(opts.outPath), 0.0);

    int consecutiveDuplErrors = 0;
    int consecutiveEncodeErrors = 0;
    bool abortedOnEncodeError = false;
    HRESULT lastEncodeHr = S_OK;

    while (true) {
        if (FileExistsW(opts.stopFlagPath)) {
            LogMsg("Stop flag detected.");
            break;
        }

        LARGE_INTEGER now = {};
        QueryPerformanceCounter(&now);
        double elapsedSec = (double)(now.QuadPart - loopStartQpc.QuadPart) / (double)g_qpcFreq.QuadPart;
        if (opts.maxSeconds > 0 && elapsedSec >= (double)opts.maxSeconds) {
            LogMsg("Max duration reached (%d sec).", opts.maxSeconds);
            break;
        }

        UINT waitMs = 1;
        if (now.QuadPart < nextTickQpc) {
            double remMs = (double)(nextTickQpc - now.QuadPart) * 1000.0 / (double)g_qpcFreq.QuadPart;
            if (remMs > 16.0) waitMs = 16;
            else if (remMs >= 2.0) waitMs = (UINT)(remMs - 1.0);
        }

        bool resChanged = false;
        int acq = TryAcquireFrame(pipe, waitMs, &resChanged);
        if (acq == 1) {
            visualFrames++;
            consecutiveDuplErrors = 0;
            if (resChanged) {
                LogMsg("Screen orientation/size changed to %ux%u", pipe.srcW, pipe.srcH);
            }
        } else if (acq < 0) {
            consecutiveDuplErrors++;
            if (consecutiveDuplErrors == 1 || (consecutiveDuplErrors % 10) == 0) {
                LogMsg("DXGI reinitializing duplication (attempt %d)", consecutiveDuplErrors);
            }
            if (!InitDuplication(pipe)) {
                Sleep(15);
            }
        } else {
            consecutiveDuplErrors = 0;
        }

        QueryPerformanceCounter(&now);
        if (now.QuadPart >= nextTickQpc) {
            LONGLONG realElapsed100ns = (LONGLONG)(((double)(now.QuadPart - loopStartQpc.QuadPart) * 10000000.0) / (double)g_qpcFreq.QuadPart);
            LONGLONG pts100ns = (LONGLONG)((double)realElapsed100ns / opts.speed);
            if (pts100ns <= lastPts100ns) {
                pts100ns = lastPts100ns + encDuration100ns;
            }
            lastPts100ns = pts100ns;

            HRESULT hrEnc = EncodeFrameSample(pipe, pts100ns, encDuration100ns);
            if (SUCCEEDED(hrEnc)) {
                encodedFrames++;
                consecutiveEncodeErrors = 0;
                QueryPerformanceCounter(&now);
                fpsTracker.Push(now.QuadPart);
            } else {
                lastEncodeHr = hrEnc;
                consecutiveEncodeErrors++;
                if (consecutiveEncodeErrors <= 3 || consecutiveEncodeErrors == 8) {
                    LogMsg("EncodeFrameSample failed at frame %llu (%d/8): 0x%08X",
                           (unsigned long long)encodedFrames, consecutiveEncodeErrors, hrEnc);
                }
                if (consecutiveEncodeErrors >= 8) {
                    LogMsg("Aborting after 8 consecutive WriteSample failures (0x%08X).", hrEnc);
                    abortedOnEncodeError = true;
                    break;
                }
            }

            nextTickQpc += qpcPerFrame;
            if (now.QuadPart - nextTickQpc > qpcPerFrame * 4) {
                nextTickQpc = now.QuadPart + qpcPerFrame;
            }
        }

        if ((now.QuadPart - lastStatusQpc.QuadPart) >= statusPeriodQpc) {
            lastStatusQpc = now;
            double realSec = (double)(now.QuadPart - loopStartQpc.QuadPart) / (double)g_qpcFreq.QuadPart;
            double fpsMeasured = fpsTracker.ComputeFps(encodedFrames, realSec);
            uint64_t liveBytes = GetFileSizeW64(opts.outPath);
            if (pipe.writer) {
                MF_SINK_WRITER_STATISTICS stats = {};
                stats.cb = sizeof(stats);
                if (SUCCEEDED(pipe.writer->GetStatistics(pipe.streamIndex, &stats))) {
                    if ((uint64_t)stats.qwByteCountProcessed > liveBytes) {
                        liveBytes = (uint64_t)stats.qwByteCountProcessed;
                    }
                }
            }
            WriteStatusFile(opts.statusPath, pipe, "mp4", encodedFrames, visualFrames, fpsMeasured,
                            liveBytes, realSec * 1000.0);
        }
    }

    LARGE_INTEGER endQpc = {};
    QueryPerformanceCounter(&endQpc);
    double totalSec = (double)(endQpc.QuadPart - loopStartQpc.QuadPart) / (double)g_qpcFreq.QuadPart;
    double finalFps = (totalSec > 0.05) ? ((double)encodedFrames / totalSec) : 0.0;

    HRESULT hrFin = pipe.writer ? pipe.writer->Finalize() : S_OK;
    if (FAILED(hrFin)) {
        LogMsg("SinkWriter::Finalize failed: 0x%08X", hrFin);
    }

    int chosenTier = pipe.activeTier;
    bool chosenHw = pipe.hardwareTransforms;
    UINT chosenW = pipe.outW;
    UINT chosenH = pipe.outH;

    // CRITICAL: Release SinkWriter and all D3D/DXGI handles BEFORE checking file size or signaling done.flag!
    ReleasePipelineEncoder(pipe);
    SafeRelease(pipe.dupl);
    SafeRelease(pipe.lastDesktopTex);
    SafeRelease(pipe.videoCtx);
    SafeRelease(pipe.videoDev);
    SafeRelease(pipe.dxgiMgr);
    SafeRelease(pipe.ctx);
    SafeRelease(pipe.device);
    free(pipe.xMap);
    free(pipe.yMap);

    uint64_t finalBytes = GetFileSizeW64(opts.outPath);
    LogMsg("Capture finished: frames=%llu visual=%llu duration=%.2fs avg_fps=%.2f bytes=%llu tier=%s hrFin=0x%08X",
           (unsigned long long)encodedFrames, (unsigned long long)visualFrames,
           totalSec, finalFps, (unsigned long long)finalBytes,
           TierName(chosenTier, chosenHw), hrFin);

    int finalOk = (!abortedOnEncodeError && SUCCEEDED(hrFin) && finalBytes > 1024 && encodedFrames > 0) ? 1 : 0;
    char doneMsg[160] = {};
    if (finalOk) {
        _snprintf_s(doneMsg, _TRUNCATE, "ok");
    } else if (abortedOnEncodeError) {
        _snprintf_s(doneMsg, _TRUNCATE, "H.264 encoder failed mid-capture (0x%08X)", lastEncodeHr);
    } else {
        _snprintf_s(doneMsg, _TRUNCATE, "Finalize or output file invalid (hr=0x%08X, bytes=%llu)", hrFin, (unsigned long long)finalBytes);
    }

    WriteDoneFile(opts.doneFlagPath, finalOk, "mp4", encodedFrames, finalFps, chosenW, chosenH,
                  chosenTier, chosenHw, finalBytes, doneMsg);

    g_api.MFShutdown();
    if (SUCCEEDED(hrCom)) CoUninitialize();
    CloseLog();
    return finalOk ? 0 : 8;
}

static int RunMuxPaths(const wchar_t* videoPath, const wchar_t* audioPath,
                       const wchar_t* outPath, const wchar_t* donePath, const wchar_t* logPath) {
    InitLog(logPath);
    LogMsg("LumiaCaptureEngine --mux starting");

    if (!LoadApis()) {
        WriteDoneFile(donePath, 0, "mp4", 0, 0.0, 0, 0, 0, false, 0, "Failed to load MF DLLs");
        CloseLog();
        return 2;
    }

    HRESULT hrCom = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    HRESULT hrMf = g_api.MFStartup(MF_VERSION, MFSTARTUP_LITE);
    if (FAILED(hrMf)) {
        WriteDoneFile(donePath, 0, "mp4", 0, 0.0, 0, 0, 0, false, 0, "MFStartup failed");
        if (SUCCEEDED(hrCom)) CoUninitialize();
        CloseLog();
        return 3;
    }

    IMFSourceReader* vidReader = nullptr;
    IMFSourceReader* audReader = nullptr;
    IMFSinkWriter* writer = nullptr;
    IMFMediaType* vidNative = nullptr;
    IMFMediaType* audNative = nullptr;
    DWORD outVidStream = 0;
    DWORD outAudStream = 0;
    DeleteFileW(outPath);

    HRESULT hr = g_api.MFCreateSourceReaderFromURL(videoPath, nullptr, &vidReader);
    if (FAILED(hr)) { LogMsg("SourceReader(video) failed: 0x%08X", hr); goto mux_fail; }

    hr = g_api.MFCreateSourceReaderFromURL(audioPath, nullptr, &audReader);
    if (FAILED(hr)) { LogMsg("SourceReader(audio) failed: 0x%08X", hr); goto mux_fail; }

    hr = vidReader->GetNativeMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &vidNative);
    if (FAILED(hr)) { LogMsg("GetNativeMediaType(video) failed: 0x%08X", hr); goto mux_fail; }
    vidReader->SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, nullptr, vidNative);

    hr = audReader->GetNativeMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, &audNative);
    if (FAILED(hr)) { LogMsg("GetNativeMediaType(audio) failed: 0x%08X", hr); goto mux_fail; }
    audReader->SetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, nullptr, audNative);

    {
        IMFAttributes* wAttrs = nullptr;
        g_api.MFCreateAttributes(&wAttrs, 1);
        if (wAttrs) wAttrs->SetGUID(MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType_MPEG4);
        hr = g_api.MFCreateSinkWriterFromURL(outPath, nullptr, wAttrs, &writer);
        SafeRelease(wAttrs);
        if (FAILED(hr)) { LogMsg("MFCreateSinkWriterFromURL(mux) failed: 0x%08X", hr); goto mux_fail; }
    }

    hr = writer->AddStream(vidNative, &outVidStream);
    if (FAILED(hr)) { LogMsg("AddStream(video) failed: 0x%08X", hr); goto mux_fail; }

    hr = writer->AddStream(audNative, &outAudStream);
    if (FAILED(hr)) { LogMsg("AddStream(audio) failed: 0x%08X", hr); goto mux_fail; }

    hr = writer->BeginWriting();
    if (FAILED(hr)) { LogMsg("BeginWriting(mux) failed: 0x%08X", hr); goto mux_fail; }

    {
        IMFSample* nextVid = nullptr;
        IMFSample* nextAud = nullptr;
        LONGLONG vidPts = 0, audPts = 0;
        LONGLONG vidBase = -1, audBase = -1;
        LONGLONG maxVidPts = 0;
        bool vidEof = false, audEof = false;
        uint64_t vidSamples = 0, audSamples = 0;

        auto readNext = [](IMFSourceReader* rdr, DWORD stream, IMFSample** ppSamp,
                           LONGLONG* pPts, LONGLONG* pBase, bool* pEof) {
            while (!(*pEof) && !(*ppSamp)) {
                DWORD actual = 0, flags = 0;
                LONGLONG ts = 0;
                IMFSample* s = nullptr;
                HRESULT h = rdr->ReadSample(stream, 0, &actual, &flags, &ts, &s);
                if (FAILED(h) || (flags & MF_SOURCE_READERF_ENDOFSTREAM)) {
                    SafeRelease(s);
                    *pEof = true;
                    break;
                }
                if (s) {
                    if (*pBase < 0) *pBase = ts;
                    LONGLONG adj = ts - *pBase;
                    if (adj < 0) adj = 0;
                    s->SetSampleTime(adj);
                    *pPts = adj;
                    *ppSamp = s;
                    break;
                }
            }
        };

        while (!vidEof || !audEof) {
            readNext(vidReader, MF_SOURCE_READER_FIRST_VIDEO_STREAM, &nextVid, &vidPts, &vidBase, &vidEof);
            readNext(audReader, MF_SOURCE_READER_FIRST_AUDIO_STREAM, &nextAud, &audPts, &audBase, &audEof);

            if (vidEof && nextAud && audPts > maxVidPts + 1500000LL) {
                SafeRelease(nextAud);
                audEof = true;
                break;
            }

            if (nextVid && (!nextAud || vidPts <= audPts)) {
                HRESULT hw = writer->WriteSample(outVidStream, nextVid);
                if (SUCCEEDED(hw)) {
                    vidSamples++;
                    if (vidPts > maxVidPts) maxVidPts = vidPts;
                }
                SafeRelease(nextVid);
            } else if (nextAud) {
                HRESULT hw = writer->WriteSample(outAudStream, nextAud);
                if (SUCCEEDED(hw)) audSamples++;
                SafeRelease(nextAud);
            } else {
                break;
            }
        }
        SafeRelease(nextVid);
        SafeRelease(nextAud);

        hr = writer->Finalize();
        // CRITICAL: Close writer & readers FIRST before inspecting file size or writing mux_done.flag!
        SafeRelease(writer);
        SafeRelease(vidNative);
        SafeRelease(audNative);
        SafeRelease(vidReader);
        SafeRelease(audReader);

        uint64_t bytes = GetFileSizeW64(outPath);
        int ok = (SUCCEEDED(hr) && bytes > 1024 && vidSamples > 0) ? 1 : 0;
        LogMsg("Mux finished: vidSamples=%llu audSamples=%llu bytes=%llu hr=0x%08X",
               (unsigned long long)vidSamples, (unsigned long long)audSamples,
               (unsigned long long)bytes, hr);
        WriteDoneFile(donePath, ok, "mp4", vidSamples, 0.0, 0, 0, 0, true, bytes, ok ? "mux_ok" : "mux_failed");

        g_api.MFShutdown();
        if (SUCCEEDED(hrCom)) CoUninitialize();
        CloseLog();
        return ok ? 0 : 4;
    }

mux_fail:
    SafeRelease(writer);
    SafeRelease(vidNative);
    SafeRelease(audNative);
    SafeRelease(vidReader);
    SafeRelease(audReader);
    DeleteFileW(outPath);
    WriteDoneFile(donePath, 0, "mp4", 0, 0.0, 0, 0, 0, false, 0, "Mux init failed");
    g_api.MFShutdown();
    if (SUCCEEDED(hrCom)) CoUninitialize();
    CloseLog();
    return 5;
}

static int RunMuxDirMode(const wchar_t* sessionDir) {
    wchar_t videoPath[640] = {};
    wchar_t audioPath[640] = {};
    wchar_t outPath[640] = {};
    wchar_t donePath[640] = {};
    wchar_t logPath[640] = {};

    _snwprintf_s(videoPath, _TRUNCATE, L"%s\\raw_video.mp4", sessionDir);
    _snwprintf_s(audioPath, _TRUNCATE, L"%s\\mic_audio.m4a", sessionDir);
    _snwprintf_s(outPath, _TRUNCATE, L"%s\\final_muxed.mp4", sessionDir);
    _snwprintf_s(donePath, _TRUNCATE, L"%s\\mux_done.flag", sessionDir);
    _snwprintf_s(logPath, _TRUNCATE, L"%s\\mux_log.txt", sessionDir);

    return RunMuxPaths(videoPath, audioPath, outPath, donePath, logPath);
}

static void AppendQuotedArgW(wchar_t* dst, size_t dstChars, const wchar_t* arg, bool addLeadingSpace) {
    if (!dst || dstChars == 0 || !arg) return;
    size_t cur = wcsnlen(dst, dstChars);
    if (addLeadingSpace && cur + 1 < dstChars) {
        dst[cur++] = L' ';
        dst[cur] = L'\0';
    }
    if (cur + 3 >= dstChars) return;
    dst[cur++] = L'"';
    for (size_t i = 0; arg[i] != L'\0' && cur + 2 < dstChars; i++) {
        dst[cur++] = arg[i];
    }
    dst[cur++] = L'"';
    dst[cur] = L'\0';
}

static bool TrySpawnDetachedProcess(LPCWSTR appPath, LPWSTR cmdLine, DWORD* outPid, DWORD* outLastErr) {
    if (outPid) *outPid = 0;
    if (outLastErr) *outLastErr = 0;

    const DWORD flagOptions[] = {
        DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP | CREATE_BREAKAWAY_FROM_JOB,
        DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP,
        CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP,
        CREATE_NEW_PROCESS_GROUP
    };

    DWORD lastErr = 0;
    for (size_t i = 0; i < sizeof(flagOptions) / sizeof(flagOptions[0]); i++) {
        STARTUPINFOW si = {};
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi = {};

        BOOL ok = CreateProcessW(appPath, cmdLine, nullptr, nullptr, FALSE,
                                 flagOptions[i], nullptr, nullptr, &si, &pi);
        if (ok) {
            if (outPid) *outPid = pi.dwProcessId;
            if (outLastErr) *outLastErr = 0;
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return true;
        }
        lastErr = GetLastError();
    }

    if (outLastErr) *outLastErr = lastErr;
    return false;
}

static void WriteDetachStatusFile(const wchar_t* path, bool detached, DWORD pid, DWORD gle) {
    if (!path || !path[0]) return;
    char buf[192] = {};
    int n = _snprintf_s(buf, _TRUNCATE, "detached=%d\npid=%lu\ngle=%lu\n",
                        detached ? 1 : 0, (unsigned long)pid, (unsigned long)gle);
    if (n > 0) {
        WriteAllBytesAtomicW(path, buf, (DWORD)n);
    }
}

static int RunDetachMode(int argc, wchar_t* argv[], const CaptureOptions& opts) {
    wchar_t exePath[MAX_PATH] = {};
    DWORD exeLen = GetModuleFileNameW(nullptr, exePath, MAX_PATH);
    if (exeLen == 0 || exeLen >= MAX_PATH) {
        WriteDetachStatusFile(opts.detachStatusPath, false, 0, GetLastError());
        return RunCaptureMode(opts);
    }

    wchar_t cmdLine[4096] = {};
    AppendQuotedArgW(cmdLine, sizeof(cmdLine) / sizeof(cmdLine[0]), exePath, false);
    for (int i = 1; i < argc; i++) {
        if (wcscmp(argv[i], L"--detach") == 0) {
            continue;
        }
        AppendQuotedArgW(cmdLine, sizeof(cmdLine) / sizeof(cmdLine[0]), argv[i], true);
    }

    DWORD pid = 0;
    DWORD gle = 0;
    if (TrySpawnDetachedProcess(exePath, cmdLine, &pid, &gle)) {
        WriteDetachStatusFile(opts.detachStatusPath, true, pid, 0);
        return 0;
    }

    WriteDetachStatusFile(opts.detachStatusPath, false, 0, gle);
    return RunCaptureMode(opts);
}

static int RunDetachBatMode(int argc, wchar_t* argv[]) {
    if (argc < 3) {
        return 1;
    }
    const wchar_t* batPath = argv[2];
    const wchar_t* statusPath = (argc >= 4) ? argv[3] : nullptr;
    const wchar_t* cmdExe = L"C:\\Windows\\System32\\cmd.exe";

    wchar_t cmdLine[2048] = {};
    _snwprintf_s(cmdLine, _TRUNCATE, L"\"%s\" /c \"%s\"", cmdExe, batPath);

    DWORD pid = 0;
    DWORD gle = 0;
    bool ok = TrySpawnDetachedProcess(cmdExe, cmdLine, &pid, &gle);
    WriteDetachStatusFile(statusPath, ok, pid, gle);
    return ok ? 0 : 2;
}

int wmain(int argc, wchar_t* argv[]) {
    if (argc >= 3 && wcscmp(argv[1], L"--mux-dir") == 0) {
        return RunMuxDirMode(argv[2]);
    }
    if (argc >= 7 && wcscmp(argv[1], L"--mux") == 0) {
        return RunMuxPaths(argv[2], argv[3], argv[4], argv[5], argv[6]);
    }
    if (argc >= 3 && wcscmp(argv[1], L"--detach-bat") == 0) {
        return RunDetachBatMode(argc, argv);
    }

    CaptureOptions opts;
    ParseCaptureOptions(argc, argv, opts);
    if (opts.detach) {
        return RunDetachMode(argc, argv, opts);
    }
    return RunCaptureMode(opts);
}
