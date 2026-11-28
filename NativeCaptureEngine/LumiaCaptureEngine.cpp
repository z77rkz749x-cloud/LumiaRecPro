#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <objbase.h>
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

// Dynamically resolved entry points so the binary never fails loader resolution
// on minimal Windows 10 Mobile 10240 builds if an optional Media Foundation export differs.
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

typedef HRESULT(STDAPICALLTYPE* PFN_MFStartup)(ULONG Version, DWORD dwFlags);
typedef HRESULT(STDAPICALLTYPE* PFN_MFShutdown)(void);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateMediaType)(IMFMediaType** ppMFType);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateAttributes)(IMFAttributes** ppMFAttributes, UINT32 cInitialSize);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateSample)(IMFSample** ppIMFSample);
typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateMemoryBuffer)(DWORD cbMaxLength, IMFMediaBuffer** ppBuffer);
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
    HMODULE hMfPlat;
    HMODULE hMfReadWrite;

    PFN_D3D11CreateDevice D3D11CreateDevice;
    PFN_MFStartup MFStartup;
    PFN_MFShutdown MFShutdown;
    PFN_MFCreateMediaType MFCreateMediaType;
    PFN_MFCreateAttributes MFCreateAttributes;
    PFN_MFCreateSample MFCreateSample;
    PFN_MFCreateMemoryBuffer MFCreateMemoryBuffer;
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
    wchar_t tmpPath[MAX_PATH + 16] = {};
    _snwprintf_s(tmpPath, _TRUNCATE, L"%s.tmp", targetPath);

    HANDLE h = CreateFileW(tmpPath, GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h != INVALID_HANDLE_VALUE) {
        DWORD written = 0;
        WriteFile(h, data, len, &written, nullptr);
        CloseHandle(h);
        if (!MoveFileExW(tmpPath, targetPath, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
            DeleteFileW(tmpPath);
            HANDLE hDirect = CreateFileW(targetPath, GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (hDirect != INVALID_HANDLE_VALUE) {
                WriteFile(hDirect, data, len, &written, nullptr);
                CloseHandle(hDirect);
            }
        }
    }
}

static void InitLog(const wchar_t* logPath) {
    QueryPerformanceFrequency(&g_qpcFreq);
    QueryPerformanceCounter(&g_startQpc);
    if (logPath && logPath[0]) {
        g_logFile = CreateFileW(logPath, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    }
}

static void CloseLog() {
    if (g_logFile != INVALID_HANDLE_VALUE) {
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

    char line[1152] = {};
    int n = _snprintf_s(line, _TRUNCATE, "[%.3fs] %s\r\n", ElapsedMs() / 1000.0, body);
    if (n > 0) {
        DWORD written = 0;
        WriteFile(g_logFile, line, (DWORD)n, &written, nullptr);
    }
}

static bool LoadApis() {
    g_api.hD3D11 = LoadLibraryExW(L"d3d11.dll", nullptr, 0);
    g_api.hMfPlat = LoadLibraryExW(L"mfplat.dll", nullptr, 0);
    g_api.hMfReadWrite = LoadLibraryExW(L"mfreadwrite.dll", nullptr, 0);

    if (!g_api.hD3D11 || !g_api.hMfPlat || !g_api.hMfReadWrite) {
        LogMsg("LoadLibraryExW failed: d3d11=%p mfplat=%p mfreadwrite=%p gle=%lu",
               g_api.hD3D11, g_api.hMfPlat, g_api.hMfReadWrite, GetLastError());
        return false;
    }

    g_api.D3D11CreateDevice = (PFN_D3D11CreateDevice)GetProcAddress(g_api.hD3D11, "D3D11CreateDevice");
    g_api.MFStartup = (PFN_MFStartup)GetProcAddress(g_api.hMfPlat, "MFStartup");
    g_api.MFShutdown = (PFN_MFShutdown)GetProcAddress(g_api.hMfPlat, "MFShutdown");
    g_api.MFCreateMediaType = (PFN_MFCreateMediaType)GetProcAddress(g_api.hMfPlat, "MFCreateMediaType");
    g_api.MFCreateAttributes = (PFN_MFCreateAttributes)GetProcAddress(g_api.hMfPlat, "MFCreateAttributes");
    g_api.MFCreateSample = (PFN_MFCreateSample)GetProcAddress(g_api.hMfPlat, "MFCreateSample");
    g_api.MFCreateMemoryBuffer = (PFN_MFCreateMemoryBuffer)GetProcAddress(g_api.hMfPlat, "MFCreateMemoryBuffer");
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
        LogMsg("Missing core MF/D3D11 export (dxgiSurf=%p dxgiMgr=%p)",
               g_api.MFCreateDXGISurfaceBuffer, g_api.MFCreateDXGIDeviceManager);
    }
    return ok;
}

static void ComputeTargetDimensions(UINT srcW, UINT srcH, int resPreset, UINT* outW, UINT* outH) {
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

    UINT w = (UINT)((double)srcW * scale + 0.5);
    UINT h = (UINT)((double)srcH * scale + 0.5);

    // Align down to multiples of 4 for hardware NV12 & H.264 MFT compatibility.
    w = (w / 4u) * 4u;
    h = (h / 4u) * 4u;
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

static HRESULT CreateH264OutputMediaType(UINT width, UINT height, UINT fps, UINT bitrate, bool withProfile, IMFMediaType** ppType) {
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
    if (SUCCEEDED(hr) && withProfile) {
        type->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main);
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

    hr = type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = type->SetGUID(MF_MT_SUBTYPE, subtype);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (SUCCEEDED(hr)) hr = MFSetAttributeSize(type, MF_MT_FRAME_SIZE, width, height);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(type, MF_MT_FRAME_RATE, fps, 1);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(type, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_DEFAULT_STRIDE, stride);
    if (SUCCEEDED(hr)) hr = type->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);

    if (SUCCEEDED(hr)) {
        *ppType = type;
    } else {
        SafeRelease(type);
    }
    return hr;
}

static const int kRingSize = 4;

enum EncoderTier {
    TIER_GPU_NV12 = 1,
    TIER_GPU_RGB32 = 2,
    TIER_CPU_NV12_HW = 3,
    TIER_CPU_RGB32 = 4
};

static const char* TierName(int tier, bool hw) {
    switch (tier) {
        case TIER_GPU_NV12: return "GPU-NV12";
        case TIER_GPU_RGB32: return "GPU-RGB32";
        case TIER_CPU_NV12_HW: return hw ? "CPU-NV12-HW" : "CPU-NV12-SW";
        case TIER_CPU_RGB32: return hw ? "CPU-RGB32-HW" : "CPU-RGB32-SW";
        default: return "Unknown";
    }
}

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

    UINT outW;
    UINT outH;
    UINT fps;
    UINT bitrate;

    int activeTier;
    bool hardwareTransforms;
    IMFSinkWriter* writer;
    DWORD streamIndex;

    // GPU tier ring buffers
    ID3D11Texture2D* gpuRing[kRingSize];
    ID3D11VideoProcessorOutputView* gpuVpOut[kRingSize];
    UINT ringIdx;

    // CPU fallback staging + scaling
    ID3D11Texture2D* gpuScaledBgra;
    ID3D11VideoProcessorOutputView* gpuScaledVpOut;
    ID3D11Texture2D* stagingTex;
    UINT stagingW;
    UINT stagingH;
    UINT* xMap;
    UINT* yMap;
    UINT mapSrcW;
    UINT mapSrcH;
    UINT mapOutW;
    UINT mapOutH;
    RECT mapDstRect;
};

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
}

static bool EnsureDesktopTex(VideoPipeline& p, UINT w, UINT h, DXGI_FORMAT fmt) {
    if (p.lastDesktopTex && p.srcW == w && p.srcH == h) {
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
        // Retry with BindFlags = 0 in case driver forbids SHADER_RESOURCE on format
        desc.BindFlags = 0;
        hr = p.device->CreateTexture2D(&desc, nullptr, &p.lastDesktopTex);
    }
    if (FAILED(hr)) {
        LogMsg("CreateTexture2D(lastDesktopTex %ux%u fmt=%u) failed: 0x%08X", w, h, (UINT)fmt, hr);
        return false;
    }

    p.srcW = w;
    p.srcH = h;
    return true;
}

static bool EnsureVideoProcessorForCurrentSource(VideoPipeline& p, bool outputNv12) {
    if (!p.videoDev || !p.videoCtx) return false;

    if (p.vp && p.vpEnum && p.vpSrcW == p.srcW && p.vpSrcH == p.srcH &&
        p.vpOutW == p.outW && p.vpOutH == p.outH && p.vpOutputNv12 == outputNv12) {
        if (!p.lastDesktopVpIn && p.lastDesktopTex) {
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

    // Configure aspect-preserving rects + color space
    RECT srcRect = {};
    RECT dstRect = {};
    ComputeAspectRect(p.srcW, p.srcH, p.outW, p.outH, &srcRect, &dstRect);
    RECT fullTarget = { 0, 0, (LONG)p.outW, (LONG)p.outH };

    p.videoCtx->VideoProcessorSetStreamFrameFormat(p.vp, 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
    p.videoCtx->VideoProcessorSetStreamSourceRect(p.vp, 0, TRUE, &srcRect);
    p.videoCtx->VideoProcessorSetStreamDestRect(p.vp, 0, TRUE, &dstRect);
    p.videoCtx->VideoProcessorSetOutputTargetRect(p.vp, TRUE, &fullTarget);

    D3D11_VIDEO_COLOR bg = {};
    bg.RGBA.A = 1.0f;
    p.videoCtx->VideoProcessorSetOutputBackgroundColor(p.vp, FALSE, &bg);

    D3D11_VIDEO_PROCESSOR_COLOR_SPACE inCs = {};
    inCs.Usage = 0;
    inCs.RGB_Range = 0; // Full 0-255 RGB from desktop
    inCs.YCbCr_Matrix = 1;
    p.videoCtx->VideoProcessorSetStreamColorSpace(p.vp, 0, &inCs);

    D3D11_VIDEO_PROCESSOR_COLOR_SPACE outCs = {};
    outCs.Usage = 0;
    outCs.RGB_Range = 0;
    outCs.YCbCr_Matrix = outputNv12 ? 1 : 0; // BT.709 for HD NV12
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
    IDXGIOutput* output = nullptr;
    IDXGIOutput1* output1 = nullptr;

    HRESULT hr = p.device->QueryInterface(__uuidof(IDXGIDevice), (void**)&dxgiDev);
    if (FAILED(hr)) { LogMsg("QI IDXGIDevice failed: 0x%08X", hr); return false; }

    hr = dxgiDev->GetParent(__uuidof(IDXGIAdapter), (void**)&adapter);
    SafeRelease(dxgiDev);
    if (FAILED(hr)) { LogMsg("GetParent IDXGIAdapter failed: 0x%08X", hr); return false; }

    hr = adapter->EnumOutputs(0, &output);
    SafeRelease(adapter);
    if (FAILED(hr)) { LogMsg("EnumOutputs(0) failed: 0x%08X", hr); return false; }

    hr = output->QueryInterface(__uuidof(IDXGIOutput1), (void**)&output1);
    SafeRelease(output);
    if (FAILED(hr)) { LogMsg("QI IDXGIOutput1 failed: 0x%08X", hr); return false; }

    hr = output1->DuplicateOutput(p.device, &p.dupl);
    SafeRelease(output1);
    if (FAILED(hr)) {
        LogMsg("DuplicateOutput failed: 0x%08X", hr);
        return false;
    }
    return true;
}

// Returns: 1 = updated frame, 0 = timeout (no screen change), -1 = access lost / error
static int TryAcquireFrame(VideoPipeline& p, UINT timeoutMs, bool* resolutionChanged) {
    if (resolutionChanged) *resolutionChanged = false;
    if (!p.dupl) return -1;

    IDXGIResource* res = nullptr;
    DXGI_OUTDUPL_FRAME_INFO info = {};
    HRESULT hr = p.dupl->AcquireNextFrame(timeoutMs, &info, &res);
    if (hr == DXGI_ERROR_WAIT_TIMEOUT) {
        return 0;
    }
    if (hr == DXGI_ERROR_ACCESS_LOST) {
        SafeRelease(res);
        return -1;
    }
    if (FAILED(hr)) {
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
            if (EnsureDesktopTex(p, desc.Width, desc.Height, desc.Format)) {
                p.ctx->CopyResource(p.lastDesktopTex, gpuTex);
                updated = (info.LastPresentTime.QuadPart != 0 || info.AccumulatedFrames > 0 || p.srcW > 0);
            }
            SafeRelease(gpuTex);
        }
        SafeRelease(res);
    }

    p.dupl->ReleaseFrame();
    return updated ? 1 : 0;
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

static bool EnsureCpuStaging(VideoPipeline& p, UINT w, UINT h) {
    if (p.stagingTex && p.stagingW == w && p.stagingH == h) {
        return true;
    }
    SafeRelease(p.stagingTex);
    D3D11_TEXTURE2D_DESC sd = {};
    sd.Width = w;
    sd.Height = h;
    sd.MipLevels = 1;
    sd.ArraySize = 1;
    sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    sd.SampleDesc.Count = 1;
    sd.Usage = D3D11_USAGE_STAGING;
    sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    HRESULT hr = p.device->CreateTexture2D(&sd, nullptr, &p.stagingTex);
    if (FAILED(hr)) {
        LogMsg("CreateTexture2D(staging %ux%u) failed: 0x%08X", w, h, hr);
        return false;
    }
    p.stagingW = w;
    p.stagingH = h;
    return true;
}

static void ConvertBgraToNv12(const BYTE* srcData, UINT srcPitch, UINT srcW, UINT srcH,
                              BYTE* dstNv12, UINT outW, UINT outH,
                              const UINT* xMap, const UINT* yMap, bool directSameSize) {
    BYTE* dstY = dstNv12;
    BYTE* dstUV = dstNv12 + (outW * outH);

    if (directSameSize) {
        for (UINT y = 0; y < outH; y++) {
            const BYTE* row = srcData + y * srcPitch;
            BYTE* yLine = dstY + y * outW;
            if ((y & 1u) == 0) {
                BYTE* uvLine = dstUV + (y >> 1) * outW;
                for (UINT x = 0; x < outW; x += 2) {
                    const BYTE* p0 = row + x * 4;
                    int b0 = p0[0], g0 = p0[1], r0 = p0[2];
                    int y0 = ((66 * r0 + 129 * g0 + 25 * b0 + 128) >> 8) + 16;

                    const BYTE* p1 = p0 + 4;
                    int b1 = p1[0], g1 = p1[1], r1 = p1[2];
                    int y1 = ((66 * r1 + 129 * g1 + 25 * b1 + 128) >> 8) + 16;

                    yLine[x] = (BYTE)y0;
                    yLine[x + 1] = (BYTE)y1;

                    int u = ((-38 * r0 - 74 * g0 + 112 * b0 + 128) >> 8) + 128;
                    int v = ((112 * r0 - 94 * g0 - 18 * b0 + 128) >> 8) + 128;
                    uvLine[x] = (BYTE)u;
                    uvLine[x + 1] = (BYTE)v;
                }
            } else {
                for (UINT x = 0; x < outW; x += 2) {
                    const BYTE* p0 = row + x * 4;
                    yLine[x] = (BYTE)(((66 * p0[2] + 129 * p0[1] + 25 * p0[0] + 128) >> 8) + 16);
                    const BYTE* p1 = p0 + 4;
                    yLine[x + 1] = (BYTE)(((66 * p1[2] + 129 * p1[1] + 25 * p1[0] + 128) >> 8) + 16);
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
                        const BYTE* p0 = row + sx0 * 4;
                        int b0 = p0[0], g0 = p0[1], r0 = p0[2];
                        yLine[x] = (BYTE)(((66 * r0 + 129 * g0 + 25 * b0 + 128) >> 8) + 16);

                        const BYTE* p1 = row + sx1 * 4;
                        yLine[x + 1] = (BYTE)(((66 * p1[2] + 129 * p1[1] + 25 * p1[0] + 128) >> 8) + 16);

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
                        const BYTE* p0 = row + sx0 * 4;
                        const BYTE* p1 = row + sx1 * 4;
                        yLine[x] = (BYTE)(((66 * p0[2] + 129 * p0[1] + 25 * p0[0] + 128) >> 8) + 16);
                        yLine[x + 1] = (BYTE)(((66 * p1[2] + 129 * p1[1] + 25 * p1[0] + 128) >> 8) + 16);
                    }
                }
            }
        }
    }
}

static void CopyScaleBgra(const BYTE* srcData, UINT srcPitch,
                          BYTE* dstBgra, UINT outW, UINT outH,
                          const UINT* xMap, const UINT* yMap, bool directSameSize) {
    UINT dstPitch = outW * 4u;
    if (directSameSize) {
        if (srcPitch == dstPitch) {
            memcpy(dstBgra, srcData, (size_t)dstPitch * outH);
        } else {
            for (UINT y = 0; y < outH; y++) {
                memcpy(dstBgra + y * dstPitch, srcData + y * srcPitch, dstPitch);
            }
        }
        return;
    }

    for (UINT y = 0; y < outH; y++) {
        UINT sy = yMap[y];
        uint32_t* dstRow = (uint32_t*)(dstBgra + y * dstPitch);
        if (sy == 0xFFFFFFFFu) {
            memset(dstRow, 0, dstPitch);
            continue;
        }
        const uint32_t* srcRow = (const uint32_t*)(srcData + sy * srcPitch);
        for (UINT x = 0; x < outW; x++) {
            UINT sx = xMap[x];
            dstRow[x] = (sx == 0xFFFFFFFFu) ? 0xFF000000u : srcRow[sx];
        }
    }
}

static HRESULT EncodeFrameSample(VideoPipeline& p, LONGLONG pts100ns, LONGLONG dur100ns) {
    IMFSample* sample = nullptr;
    IMFMediaBuffer* buffer = nullptr;
    HRESULT hr = S_OK;

    if (p.activeTier == TIER_GPU_NV12 || p.activeTier == TIER_GPU_RGB32) {
        bool nv12 = (p.activeTier == TIER_GPU_NV12);
        UINT idx = p.ringIdx % kRingSize;
        p.ringIdx++;

        ID3D11Texture2D* targetTex = p.gpuRing[idx];
        if (!nv12 && p.srcW == p.outW && p.srcH == p.outH) {
            // Fast path: identical resolution BGRA -> direct GPU CopyResource (zero shader overhead)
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
            if (SUCCEEDED(buf2d->GetContiguousLength(&contigLen))) {
                buffer->SetCurrentLength(contigLen);
            }
            SafeRelease(buf2d);
        } else {
            DWORD fallbackLen = nv12 ? (p.outW * p.outH * 3u / 2u) : (p.outW * p.outH * 4u);
            buffer->SetCurrentLength(fallbackLen);
        }
    } else {
        // CPU-NV12 or CPU-RGB32 path: use GPU VideoProcessor downscale if available before staging CopyResource!
        bool useGpuDownscale = false;
        if ((p.srcW != p.outW || p.srcH != p.outH) && p.gpuScaledBgra && EnsureVideoProcessorForCurrentSource(p, false)) {
            D3D11_VIDEO_PROCESSOR_STREAM stream = {};
            stream.Enable = TRUE;
            stream.pInputSurface = p.lastDesktopVpIn;
            if (SUCCEEDED(p.videoCtx->VideoProcessorBlt(p.vp, p.gpuScaledVpOut, 0, 1, &stream))) {
                useGpuDownscale = true;
            }
        }

        UINT readW = useGpuDownscale ? p.outW : p.srcW;
        UINT readH = useGpuDownscale ? p.outH : p.srcH;
        ID3D11Texture2D* readSrc = useGpuDownscale ? p.gpuScaledBgra : p.lastDesktopTex;
        if (!EnsureCpuStaging(p, readW, readH)) return E_FAIL;

        p.ctx->CopyResource(p.stagingTex, readSrc);

        D3D11_MAPPED_SUBRESOURCE mapped = {};
        hr = p.ctx->Map(p.stagingTex, 0, D3D11_MAP_READ, 0, &mapped);
        if (FAILED(hr)) return hr;

        bool isNv12 = (p.activeTier == TIER_CPU_NV12_HW);
        DWORD bufBytes = isNv12 ? (p.outW * p.outH * 3u / 2u) : (p.outW * p.outH * 4u);
        hr = g_api.MFCreateMemoryBuffer(bufBytes, &buffer);
        if (SUCCEEDED(hr)) {
            BYTE* dstPtr = nullptr;
            hr = buffer->Lock(&dstPtr, nullptr, nullptr);
            if (SUCCEEDED(hr)) {
                bool directSame = (readW == p.outW && readH == p.outH);
                if (!directSame) {
                    EnsureCpuScaleMap(p);
                }
                if (isNv12) {
                    ConvertBgraToNv12((const BYTE*)mapped.pData, mapped.RowPitch, readW, readH,
                                      dstPtr, p.outW, p.outH, p.xMap, p.yMap, directSame);
                } else {
                    CopyScaleBgra((const BYTE*)mapped.pData, mapped.RowPitch,
                                  dstPtr, p.outW, p.outH, p.xMap, p.yMap, directSame);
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
    if (SUCCEEDED(hr)) {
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
    }
    SafeRelease(p.gpuScaledBgra);
    SafeRelease(p.stagingTex);
}

static bool TryConfigureTier(VideoPipeline& p, const wchar_t* outPath, int tier, bool hwTransforms, bool withProfile) {
    ReleasePipelineEncoder(p);
    DeleteFileW(outPath);

    p.activeTier = tier;
    p.hardwareTransforms = hwTransforms;
    p.ringIdx = 0;

    bool isGpuTier = (tier == TIER_GPU_NV12 || tier == TIER_GPU_RGB32);
    bool isNv12 = (tier == TIER_GPU_NV12 || tier == TIER_CPU_NV12_HW);

    if (isGpuTier) {
        if (!p.dxgiMgr || !g_api.MFCreateDXGISurfaceBuffer) {
            return false;
        }
        if (!isNv12 && (p.srcW != p.outW || p.srcH != p.outH) && (!p.videoDev || !p.videoCtx)) {
            return false;
        }
        if (isNv12 && (!p.videoDev || !p.videoCtx)) {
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
            td.BindFlags = D3D11_BIND_RENDER_TARGET;
            HRESULT hrTex = p.device->CreateTexture2D(&td, nullptr, &p.gpuRing[i]);
            if (FAILED(hrTex)) {
                LogMsg("Tier %s CreateTexture2D(ring) failed: 0x%08X", TierName(tier, hwTransforms), hrTex);
                ReleasePipelineEncoder(p);
                return false;
            }
        }
    } else if (p.videoDev && p.videoCtx && (p.srcW != p.outW || p.srcH != p.outH)) {
        // Optional GPU prescaler for fast CPU fallback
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
    HRESULT hr = g_api.MFCreateAttributes(&attrs, 5);
    if (FAILED(hr)) { ReleasePipelineEncoder(p); return false; }

    attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, hwTransforms ? TRUE : FALSE);
    attrs->SetUINT32(MF_LOW_LATENCY, TRUE);
    attrs->SetUINT32(MF_SINK_WRITER_DISABLE_THROTTLING, TRUE);
    attrs->SetGUID(MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType_MPEG4);
    if (isGpuTier && p.dxgiMgr) {
        attrs->SetUnknown(MF_SINK_WRITER_D3D_MANAGER, p.dxgiMgr);
    }

    hr = g_api.MFCreateSinkWriterFromURL(outPath, nullptr, attrs, &p.writer);
    SafeRelease(attrs);
    if (FAILED(hr)) {
        LogMsg("Tier %s (%s) MFCreateSinkWriterFromURL failed: 0x%08X",
               TierName(tier, hwTransforms), withProfile ? "Main" : "NoProf", hr);
        ReleasePipelineEncoder(p);
        return false;
    }

    IMFMediaType* outType = nullptr;
    hr = CreateH264OutputMediaType(p.outW, p.outH, p.fps, p.bitrate, withProfile, &outType);
    if (SUCCEEDED(hr)) {
        hr = p.writer->AddStream(outType, &p.streamIndex);
        SafeRelease(outType);
    }
    if (FAILED(hr)) {
        LogMsg("Tier %s AddStream failed: 0x%08X", TierName(tier, hwTransforms), hr);
        ReleasePipelineEncoder(p);
        return false;
    }

    IMFMediaType* inType = nullptr;
    GUID inSubtype = isNv12 ? MFVideoFormat_NV12 : MFVideoFormat_RGB32;
    UINT stride = isNv12 ? p.outW : (p.outW * 4u);
    hr = CreateUncompressedInputMediaType(inSubtype, p.outW, p.outH, p.fps, stride, &inType);
    if (SUCCEEDED(hr)) {
        hr = p.writer->SetInputMediaType(p.streamIndex, inType, nullptr);
        SafeRelease(inType);
    }
    if (FAILED(hr)) {
        LogMsg("Tier %s SetInputMediaType failed: 0x%08X", TierName(tier, hwTransforms), hr);
        ReleasePipelineEncoder(p);
        return false;
    }

    hr = p.writer->BeginWriting();
    if (FAILED(hr)) {
        LogMsg("Tier %s BeginWriting failed: 0x%08X", TierName(tier, hwTransforms), hr);
        ReleasePipelineEncoder(p);
        return false;
    }

    // End-to-end probe on Frame 0 so lazy MFT failures are caught before entering the main loop!
    LONGLONG dur100ns = 10000000LL / (LONGLONG)p.fps;
    hr = EncodeFrameSample(p, 0, dur100ns);
    if (FAILED(hr)) {
        LogMsg("Tier %s Frame0 WriteSample probe failed: 0x%08X", TierName(tier, hwTransforms), hr);
        ReleasePipelineEncoder(p);
        DeleteFileW(outPath);
        return false;
    }

    LogMsg("Selected active encoder tier: %s (%ux%u @ %u FPS, %u bps, profile=%s)",
           TierName(tier, hwTransforms), p.outW, p.outH, p.fps, p.bitrate, withProfile ? "Main" : "Auto");
    return true;
}

static bool SelectWorkingEncoderTier(VideoPipeline& p, const wchar_t* outPath) {
    struct Candidate { int tier; bool hw; bool prof; };
    const Candidate table[] = {
        { TIER_GPU_NV12,    true,  true  },
        { TIER_GPU_NV12,    true,  false },
        { TIER_GPU_RGB32,   true,  true  },
        { TIER_GPU_RGB32,   true,  false },
        { TIER_CPU_NV12_HW, true,  true  },
        { TIER_CPU_NV12_HW, true,  false },
        { TIER_CPU_RGB32,   true,  true  },
        { TIER_CPU_RGB32,   true,  false },
        { TIER_CPU_NV12_HW, false, false },
        { TIER_CPU_RGB32,   false, false }
    };

    for (size_t i = 0; i < sizeof(table) / sizeof(table[0]); i++) {
        if (TryConfigureTier(p, outPath, table[i].tier, table[i].hw, table[i].prof)) {
            return true;
        }
    }
    return false;
}

static void WriteStatusFile(const wchar_t* statusPath, const VideoPipeline& p, uint64_t frames,
                            uint64_t visualFrames, double fpsMeasured, uint64_t bytes, double elapsedMs) {
    if (!statusPath || !statusPath[0]) return;
    char buf[512] = {};
    int n = _snprintf_s(
        buf, _TRUNCATE,
        "state=recording\n"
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

static void WriteDoneFile(const wchar_t* donePath, int ok, uint64_t frames, double fpsMeasured,
                          UINT outW, UINT outH, int tier, bool hw, uint64_t bytes, const char* msg) {
    if (!donePath || !donePath[0]) return;
    char buf[768] = {};
    int n = _snprintf_s(
        buf, _TRUNCATE,
        "ok=%d\n"
        "frames=%llu\n"
        "fps=%.2f\n"
        "width=%u\n"
        "height=%u\n"
        "tier=%d\n"
        "tier_name=%s\n"
        "bytes=%llu\n"
        "message=%s\n",
        ok,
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

static int RunCaptureMode(int argc, wchar_t* argv[]) {
    const wchar_t* outPath = nullptr;
    const wchar_t* statusPath = nullptr;
    const wchar_t* stopFlagPath = nullptr;
    const wchar_t* doneFlagPath = nullptr;
    const wchar_t* logPath = nullptr;
    int resPreset = 2;
    UINT targetFps = 60;
    UINT bitrateBps = 12000000;
    int maxSeconds = 0;
    double speed = 1.0;

    for (int i = 1; i < argc; i++) {
        if (wcscmp(argv[i], L"--detach") == 0) {
            continue;
        }
        if (i + 1 >= argc) {
            break;
        }
        if (wcscmp(argv[i], L"--out") == 0) outPath = argv[++i];
        else if (wcscmp(argv[i], L"--status") == 0) statusPath = argv[++i];
        else if (wcscmp(argv[i], L"--stop") == 0) stopFlagPath = argv[++i];
        else if (wcscmp(argv[i], L"--done") == 0) doneFlagPath = argv[++i];
        else if (wcscmp(argv[i], L"--log") == 0) logPath = argv[++i];
        else if (wcscmp(argv[i], L"--res") == 0) resPreset = _wtoi(argv[++i]);
        else if (wcscmp(argv[i], L"--fps") == 0) targetFps = (UINT)_wtoi(argv[++i]);
        else if (wcscmp(argv[i], L"--bitrate") == 0) bitrateBps = (UINT)_wtoi(argv[++i]);
        else if (wcscmp(argv[i], L"--maxsec") == 0) maxSeconds = _wtoi(argv[++i]);
        else if (wcscmp(argv[i], L"--speed") == 0) speed = _wtof(argv[++i]);
    }

    if (targetFps < 1) targetFps = 1;
    if (targetFps > 60) targetFps = 60;
    if (bitrateBps < 500000) bitrateBps = 500000;
    if (bitrateBps > 50000000) bitrateBps = 50000000;
    if (speed < 0.25 || speed > 8.0) speed = 1.0;

    InitLog(logPath);
    LogMsg("LumiaCaptureEngine starting: res=%d fps=%u bitrate=%u maxsec=%d speed=%.2f",
           resPreset, targetFps, bitrateBps, maxSeconds, speed);

    if (!outPath || !outPath[0]) {
        LogMsg("Missing --out path");
        WriteDoneFile(doneFlagPath, 0, 0, 0.0, 0, 0, 0, false, 0, "Missing --out path");
        CloseLog();
        return 1;
    }

    if (!LoadApis()) {
        WriteDoneFile(doneFlagPath, 0, 0, 0.0, 0, 0, 0, false, 0, "Failed to load D3D11/MediaFoundation DLLs");
        CloseLog();
        return 2;
    }

    HRESULT hrCom = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    HRESULT hrMf = g_api.MFStartup(MF_VERSION, MFSTARTUP_LITE);
    if (FAILED(hrMf)) {
        LogMsg("MFStartup failed: 0x%08X", hrMf);
        WriteDoneFile(doneFlagPath, 0, 0, 0.0, 0, 0, 0, false, 0, "MFStartup failed");
        if (SUCCEEDED(hrCom)) CoUninitialize();
        CloseLog();
        return 3;
    }

    VideoPipeline pipe = {};
    pipe.fps = targetFps;
    pipe.bitrate = bitrateBps;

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
        WriteDoneFile(doneFlagPath, 0, 0, 0.0, 0, 0, 0, false, 0, "D3D11CreateDevice failed");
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
        WriteDoneFile(doneFlagPath, 0, 0, 0.0, 0, 0, 0, false, 0, "IDXGIOutput1::DuplicateOutput failed");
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
        if (FileExistsW(stopFlagPath)) break;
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

    if (!gotFirstFrame) {
        LogMsg("Failed to acquire initial frame from Desktop Duplication");
        WriteDoneFile(doneFlagPath, 0, 0, 0.0, 0, 0, 0, false, 0, "No frame acquired from DXGI");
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

    ComputeTargetDimensions(pipe.srcW, pipe.srcH, resPreset, &pipe.outW, &pipe.outH);
    LogMsg("Desktop source=%ux%u -> Target output=%ux%u", pipe.srcW, pipe.srcH, pipe.outW, pipe.outH);

    if (!SelectWorkingEncoderTier(pipe, outPath)) {
        LogMsg("All 4 encoder tiers failed!");
        WriteDoneFile(doneFlagPath, 0, 0, 0.0, pipe.outW, pipe.outH, 0, false, 0, "All H.264 encoder tiers failed");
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
        return 7;
    }

    // Frame 0 already encoded by TryConfigureTier probe!
    uint64_t encodedFrames = 1;
    uint64_t visualFrames = 1;

    LARGE_INTEGER loopStartQpc = {};
    QueryPerformanceCounter(&loopStartQpc);

    LONGLONG qpcPerFrame = g_qpcFreq.QuadPart / (LONGLONG)pipe.fps;
    if (qpcPerFrame < 1) qpcPerFrame = 1;
    LONGLONG nextTickQpc = loopStartQpc.QuadPart + qpcPerFrame;
    LONGLONG frameInterval100ns = 10000000LL / (LONGLONG)pipe.fps;
    LONGLONG encDuration100ns = (LONGLONG)((double)frameInterval100ns / speed);
    if (encDuration100ns < 10000LL) encDuration100ns = 10000LL;
    LONGLONG lastPts100ns = 0;

    LARGE_INTEGER lastStatusQpc = loopStartQpc;
    LONGLONG statusPeriodQpc = (g_qpcFreq.QuadPart * 35) / 100; // 350 ms

    WriteStatusFile(statusPath, pipe, encodedFrames, visualFrames, (double)pipe.fps, GetFileSizeW64(outPath), 0.0);

    int consecutiveDuplErrors = 0;
    while (true) {
        if (FileExistsW(stopFlagPath)) {
            LogMsg("Stop flag detected.");
            break;
        }

        LARGE_INTEGER now = {};
        QueryPerformanceCounter(&now);
        double elapsedSec = (double)(now.QuadPart - loopStartQpc.QuadPart) / (double)g_qpcFreq.QuadPart;
        if (maxSeconds > 0 && elapsedSec >= (double)maxSeconds) {
            LogMsg("Max duration reached (%d sec).", maxSeconds);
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
            LONGLONG pts100ns = (LONGLONG)((double)realElapsed100ns / speed);
            if (pts100ns <= lastPts100ns) {
                pts100ns = lastPts100ns + encDuration100ns;
            }
            lastPts100ns = pts100ns;

            HRESULT hrEnc = EncodeFrameSample(pipe, pts100ns, encDuration100ns);
            if (SUCCEEDED(hrEnc)) {
                encodedFrames++;
            } else {
                LogMsg("EncodeFrameSample failed at frame %llu: 0x%08X", (unsigned long long)encodedFrames, hrEnc);
            }

            nextTickQpc += qpcPerFrame;
            if (now.QuadPart - nextTickQpc > qpcPerFrame * 4) {
                // Prevent burst catch-up if OS briefly paused thread.
                nextTickQpc = now.QuadPart + qpcPerFrame;
            }
        }

        if ((now.QuadPart - lastStatusQpc.QuadPart) >= statusPeriodQpc) {
            lastStatusQpc = now;
            double realSec = (double)(now.QuadPart - loopStartQpc.QuadPart) / (double)g_qpcFreq.QuadPart;
            double fpsMeasured = (realSec > 0.1) ? ((double)encodedFrames / realSec) : (double)pipe.fps;
            WriteStatusFile(statusPath, pipe, encodedFrames, visualFrames, fpsMeasured,
                            GetFileSizeW64(outPath), realSec * 1000.0);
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

    uint64_t finalBytes = GetFileSizeW64(outPath);
    LogMsg("Capture finished: frames=%llu visual=%llu duration=%.2fs avg_fps=%.2f bytes=%llu tier=%s",
           (unsigned long long)encodedFrames, (unsigned long long)visualFrames,
           totalSec, finalFps, (unsigned long long)finalBytes,
           TierName(pipe.activeTier, pipe.hardwareTransforms));

    int finalOk = (SUCCEEDED(hrFin) && finalBytes > 1024 && encodedFrames > 0) ? 1 : 0;
    WriteDoneFile(doneFlagPath, finalOk, encodedFrames, finalFps, pipe.outW, pipe.outH,
                  pipe.activeTier, pipe.hardwareTransforms, finalBytes,
                  finalOk ? "ok" : "Finalize or output file invalid");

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

    g_api.MFShutdown();
    if (SUCCEEDED(hrCom)) CoUninitialize();
    CloseLog();
    return finalOk ? 0 : 8;
}

static int RunMuxMode(int argc, wchar_t* argv[]) {
    if (argc < 7) {
        return 1;
    }
    const wchar_t* videoPath = argv[2];
    const wchar_t* audioPath = argv[3];
    const wchar_t* outPath = argv[4];
    const wchar_t* donePath = argv[5];
    const wchar_t* logPath = argv[6];

    InitLog(logPath);
    LogMsg("LumiaCaptureEngine --mux starting");

    if (!LoadApis()) {
        WriteDoneFile(donePath, 0, 0, 0.0, 0, 0, 0, false, 0, "Failed to load MF DLLs");
        CloseLog();
        return 2;
    }

    HRESULT hrCom = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    HRESULT hrMf = g_api.MFStartup(MF_VERSION, MFSTARTUP_LITE);
    if (FAILED(hrMf)) {
        WriteDoneFile(donePath, 0, 0, 0.0, 0, 0, 0, false, 0, "MFStartup failed");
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

    // Stream copy: AddStream(nativeType) WITHOUT SetInputMediaType -> zero video/audio re-encoding!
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
        uint64_t bytes = GetFileSizeW64(outPath);
        int ok = (SUCCEEDED(hr) && bytes > 1024 && vidSamples > 0) ? 1 : 0;
        LogMsg("Mux finished: vidSamples=%llu audSamples=%llu bytes=%llu hr=0x%08X",
               (unsigned long long)vidSamples, (unsigned long long)audSamples,
               (unsigned long long)bytes, hr);
        WriteDoneFile(donePath, ok, vidSamples, 0.0, 0, 0, 0, true, bytes, ok ? "mux_ok" : "mux_failed");

        SafeRelease(writer);
        SafeRelease(vidNative);
        SafeRelease(audNative);
        SafeRelease(vidReader);
        SafeRelease(audReader);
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
    WriteDoneFile(donePath, 0, 0, 0.0, 0, 0, 0, false, 0, "Mux init failed");
    g_api.MFShutdown();
    if (SUCCEEDED(hrCom)) CoUninitialize();
    CloseLog();
    return 5;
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

static int RunDetachMode(int argc, wchar_t* argv[]) {
    wchar_t exePath[MAX_PATH] = {};
    DWORD exeLen = GetModuleFileNameW(nullptr, exePath, MAX_PATH);
    if (exeLen == 0 || exeLen >= MAX_PATH) {
        return RunCaptureMode(argc, argv);
    }

    wchar_t cmdLine[4096] = {};
    AppendQuotedArgW(cmdLine, sizeof(cmdLine) / sizeof(cmdLine[0]), exePath, false);
    for (int i = 1; i < argc; i++) {
        if (wcscmp(argv[i], L"--detach") == 0) {
            continue;
        }
        AppendQuotedArgW(cmdLine, sizeof(cmdLine) / sizeof(cmdLine[0]), argv[i], true);
    }

    STARTUPINFOW si = {};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi = {};

    DWORD flags = DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP | CREATE_BREAKAWAY_FROM_JOB;
    BOOL ok = CreateProcessW(exePath, cmdLine, nullptr, nullptr, FALSE, flags, nullptr, nullptr, &si, &pi);
    if (!ok) {
        ok = CreateProcessW(exePath, cmdLine, nullptr, nullptr, FALSE,
                            DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP,
                            nullptr, nullptr, &si, &pi);
    }

    if (ok) {
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return 0;
    }

    return RunCaptureMode(argc, argv);
}

int wmain(int argc, wchar_t* argv[]) {
    if (argc >= 2 && wcscmp(argv[1], L"--mux") == 0) {
        return RunMuxMode(argc, argv);
    }
    for (int i = 1; i < argc; i++) {
        if (wcscmp(argv[i], L"--detach") == 0) {
            return RunDetachMode(argc, argv);
        }
    }
    return RunCaptureMode(argc, argv);
}
