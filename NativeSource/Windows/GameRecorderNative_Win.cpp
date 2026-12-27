// GameRecorder - Windows hardware encoder (Media Foundation Sink Writer, Windows 7+; HEVC needs Windows 10+).
// Uses the GPU encoder (NVENC / QuickSync / AMF via their MFTs) when available,
// falls back to the Microsoft software H.264 encoder otherwise.
// All functions are called from one encoder thread owned by the C# side.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <codecapi.h>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfreadwrite.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "ole32.lib")

#define GR_API extern "C" __declspec(dllexport)

namespace {

char g_lastError[1024] = {0};

void SetError(const char* what, HRESULT hr) {
    _snprintf_s(g_lastError, sizeof(g_lastError), _TRUNCATE, "%s (HRESULT 0x%08lX)", what, (unsigned long)hr);
}

void SetErrorText(const char* what) {
    _snprintf_s(g_lastError, sizeof(g_lastError), _TRUNCATE, "%s", what);
}

template <class T>
void SafeRelease(T*& p) {
    if (p) { p->Release(); p = nullptr; }
}

std::wstring Utf8ToWide(const char* s) {
    if (!s) return std::wstring();
    int n = MultiByteToWideChar(CP_UTF8, 0, s, -1, nullptr, 0);
    if (n <= 1) return std::wstring();
    std::wstring w((size_t)n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s, -1, &w[0], n);
    w.resize((size_t)n - 1);
    return w;
}

struct Recorder {
    IMFSinkWriter* writer = nullptr;
    DWORD videoStream = 0;
    DWORD audioStream = 0;
    int width = 0, height = 0, fps = 30;
    bool hasAudio = false;
    int sampleRate = 0, channels = 0;
    LONGLONG lastVideoTime = -1;
    LONGLONG lastAudioTime = -1;
    bool comInitialized = false;
    bool mfStarted = false;
    bool wroteVideo = false;
    std::vector<int16_t> pcm;
    std::wstring path;
};

struct Attempt {
    bool hardware;
    bool hevc;
    bool full;  // profile / color metadata / rate-control hints
};

UINT32 AacBytesPerSecond(int bitrate) {
    // The Microsoft AAC encoder only accepts these values (96/128/160/192 kbps).
    const UINT32 allowed[] = {12000, 16000, 20000, 24000};
    const UINT32 target = (UINT32)(bitrate / 8);
    UINT32 best = allowed[0];
    for (UINT32 a : allowed)
        if (a <= target) best = a;
    return best;
}

void SetColorInfo(IMFMediaType* t) {
    t->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
    t->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
    t->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
    t->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
}

HRESULT ConfigureWriter(Recorder* r, const Attempt& a, int videoBitrate, int gopFrames, int audioBitrate) {
    IMFAttributes* attrs = nullptr;
    IMFAttributes* encParams = nullptr;
    IMFMediaType* videoOut = nullptr;
    IMFMediaType* videoIn = nullptr;
    IMFMediaType* audioOut = nullptr;
    IMFMediaType* audioIn = nullptr;
    const char* stage = "MFCreateSinkWriterFromURL";

    HRESULT hr = MFCreateAttributes(&attrs, 2);
    if (SUCCEEDED(hr)) hr = attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, a.hardware ? TRUE : FALSE);
    if (SUCCEEDED(hr)) hr = attrs->SetGUID(MF_TRANSCODE_CONTAINERTYPE, MFTranscodeContainerType_MPEG4);
    if (SUCCEEDED(hr)) hr = MFCreateSinkWriterFromURL(r->path.c_str(), nullptr, attrs, &r->writer);

    // ---- encoded video stream ----
    if (SUCCEEDED(hr)) { stage = "video output type"; hr = MFCreateMediaType(&videoOut); }
    if (SUCCEEDED(hr)) hr = videoOut->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = videoOut->SetGUID(MF_MT_SUBTYPE, a.hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264);
    if (SUCCEEDED(hr)) hr = videoOut->SetUINT32(MF_MT_AVG_BITRATE, (UINT32)videoBitrate);
    if (SUCCEEDED(hr)) hr = videoOut->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (SUCCEEDED(hr)) hr = MFSetAttributeSize(videoOut, MF_MT_FRAME_SIZE, (UINT32)r->width, (UINT32)r->height);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(videoOut, MF_MT_FRAME_RATE, (UINT32)r->fps, 1);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(videoOut, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    if (SUCCEEDED(hr) && a.full) {
        if (!a.hevc) videoOut->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
        SetColorInfo(videoOut);
    }
    if (SUCCEEDED(hr)) { stage = "AddStream(video)"; hr = r->writer->AddStream(videoOut, &r->videoStream); }

    // ---- raw NV12 input ----
    if (SUCCEEDED(hr)) { stage = "video input type"; hr = MFCreateMediaType(&videoIn); }
    if (SUCCEEDED(hr)) hr = videoIn->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = videoIn->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    if (SUCCEEDED(hr)) hr = videoIn->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (SUCCEEDED(hr)) hr = MFSetAttributeSize(videoIn, MF_MT_FRAME_SIZE, (UINT32)r->width, (UINT32)r->height);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(videoIn, MF_MT_FRAME_RATE, (UINT32)r->fps, 1);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(videoIn, MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    if (SUCCEEDED(hr)) hr = videoIn->SetUINT32(MF_MT_DEFAULT_STRIDE, (UINT32)r->width);
    if (SUCCEEDED(hr) && a.full) {
        SetColorInfo(videoIn);
        if (SUCCEEDED(MFCreateAttributes(&encParams, 3))) {
            encParams->SetUINT32(CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_UnconstrainedVBR);
            encParams->SetUINT32(CODECAPI_AVEncCommonMeanBitRate, (UINT32)videoBitrate);
            encParams->SetUINT32(CODECAPI_AVEncMPVGOPSize, (UINT32)gopFrames);
        }
    }
    if (SUCCEEDED(hr)) {
        stage = "SetInputMediaType(video)";
        hr = r->writer->SetInputMediaType(r->videoStream, videoIn, encParams);
        if (FAILED(hr) && encParams) hr = r->writer->SetInputMediaType(r->videoStream, videoIn, nullptr);
    }

    // ---- audio ----
    if (SUCCEEDED(hr) && r->hasAudio) {
        stage = "audio output type";
        hr = MFCreateMediaType(&audioOut);
        if (SUCCEEDED(hr)) hr = audioOut->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        if (SUCCEEDED(hr)) hr = audioOut->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC);
        if (SUCCEEDED(hr)) hr = audioOut->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
        if (SUCCEEDED(hr)) hr = audioOut->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, (UINT32)r->sampleRate);
        if (SUCCEEDED(hr)) hr = audioOut->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, (UINT32)r->channels);
        if (SUCCEEDED(hr)) hr = audioOut->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, AacBytesPerSecond(audioBitrate));
        if (SUCCEEDED(hr)) hr = audioOut->SetUINT32(MF_MT_AAC_PAYLOAD_TYPE, 0);
        if (SUCCEEDED(hr)) { stage = "AddStream(audio)"; hr = r->writer->AddStream(audioOut, &r->audioStream); }

        if (SUCCEEDED(hr)) { stage = "audio input type"; hr = MFCreateMediaType(&audioIn); }
        if (SUCCEEDED(hr)) hr = audioIn->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        if (SUCCEEDED(hr)) hr = audioIn->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM);
        if (SUCCEEDED(hr)) hr = audioIn->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
        if (SUCCEEDED(hr)) hr = audioIn->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, (UINT32)r->sampleRate);
        if (SUCCEEDED(hr)) hr = audioIn->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, (UINT32)r->channels);
        if (SUCCEEDED(hr)) hr = audioIn->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, (UINT32)(r->channels * 2));
        if (SUCCEEDED(hr)) hr = audioIn->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (UINT32)(r->sampleRate * r->channels * 2));
        if (SUCCEEDED(hr)) { stage = "SetInputMediaType(audio)"; hr = r->writer->SetInputMediaType(r->audioStream, audioIn, nullptr); }
    }

    if (SUCCEEDED(hr)) { stage = "BeginWriting"; hr = r->writer->BeginWriting(); }
    if (FAILED(hr)) {
        SetError(stage, hr);
        SafeRelease(r->writer);
    }

    SafeRelease(attrs);
    SafeRelease(encParams);
    SafeRelease(videoOut);
    SafeRelease(videoIn);
    SafeRelease(audioOut);
    SafeRelease(audioIn);
    return hr;
}

void Cleanup(Recorder* r) {
    SafeRelease(r->writer);
    if (r->mfStarted) MFShutdown();
    if (r->comInitialized) CoUninitialize();
    delete r;
}

}  // namespace

GR_API void* GameRec_Open(const char* utf8Path, int width, int height, int fps, int videoBitrate, int gopFrames,
                          int codec, int audioSampleRate, int audioChannels, int audioBitrate) {
    g_lastError[0] = 0;
    if (!utf8Path || width < 16 || height < 16 || (width & 1) || (height & 1) || fps <= 0) {
        SetErrorText("invalid arguments");
        return nullptr;
    }
    Recorder* r = new Recorder();
    r->width = width;
    r->height = height;
    r->fps = fps;
    r->path = Utf8ToWide(utf8Path);

    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    r->comInitialized = SUCCEEDED(hr);  // RPC_E_CHANGED_MODE: thread already in STA, keep going
    hr = MFStartup(MF_VERSION);
    if (FAILED(hr)) {
        SetError("MFStartup failed", hr);
        Cleanup(r);
        return nullptr;
    }
    r->mfStarted = true;

    const bool wantAudio = audioSampleRate > 0 && (audioChannels == 1 || audioChannels == 2) &&
                           (audioSampleRate == 44100 || audioSampleRate == 48000);
    std::vector<Attempt> attempts;
    if (codec == 1) {
        attempts.push_back({true, true, true});
        attempts.push_back({false, true, true});
    }
    attempts.push_back({true, false, true});    // GPU H.264
    attempts.push_back({false, false, true});   // software H.264
    attempts.push_back({false, false, false});  // minimal software config

    for (int pass = 0; pass < (wantAudio ? 2 : 1); ++pass) {
        r->hasAudio = wantAudio && pass == 0;  // second pass: video only
        r->sampleRate = r->hasAudio ? audioSampleRate : 0;
        r->channels = r->hasAudio ? audioChannels : 0;
        for (size_t i = 0; i < attempts.size(); ++i) {
            if (SUCCEEDED(ConfigureWriter(r, attempts[i], videoBitrate, gopFrames, audioBitrate))) return r;
            DeleteFileW(r->path.c_str());
        }
    }
    Cleanup(r);
    return nullptr;
}

GR_API int GameRec_GetInputLayout(void* handle) {
    (void)handle;
    return 0;  // NV12
}

GR_API int GameRec_WriteVideo(void* handle, const uint8_t* data, int size, long long ptsUs) {
    Recorder* r = static_cast<Recorder*>(handle);
    if (!r || !r->writer) return -1;
    const DWORD expected = (DWORD)(r->width * r->height * 3 / 2);
    if (size < 0 || (DWORD)size < expected) {
        SetErrorText("frame size mismatch");
        return -2;
    }
    const LONGLONG t = ptsUs * 10;  // 100 ns units
    if (t <= r->lastVideoTime) return 1;

    IMFMediaBuffer* buf = nullptr;
    IMFSample* sample = nullptr;
    BYTE* dst = nullptr;
    HRESULT hr = MFCreateMemoryBuffer(expected, &buf);
    if (SUCCEEDED(hr)) hr = buf->Lock(&dst, nullptr, nullptr);
    if (SUCCEEDED(hr)) {
        memcpy(dst, data, expected);
        buf->Unlock();
        hr = buf->SetCurrentLength(expected);
    }
    if (SUCCEEDED(hr)) hr = MFCreateSample(&sample);
    if (SUCCEEDED(hr)) hr = sample->AddBuffer(buf);
    if (SUCCEEDED(hr)) hr = sample->SetSampleTime(t);
    if (SUCCEEDED(hr)) hr = sample->SetSampleDuration(10000000LL / r->fps);
    if (SUCCEEDED(hr)) hr = r->writer->WriteSample(r->videoStream, sample);
    SafeRelease(sample);
    SafeRelease(buf);
    if (FAILED(hr)) {
        SetError("WriteSample(video) failed", hr);
        return -3;
    }
    r->lastVideoTime = t;
    r->wroteVideo = true;
    return 0;
}

GR_API int GameRec_WriteAudio(void* handle, const float* samples, int frames, long long ptsUs) {
    Recorder* r = static_cast<Recorder*>(handle);
    if (!r || !r->writer) return -1;
    if (!r->hasAudio || frames <= 0) return 0;

    const size_t count = (size_t)frames * (size_t)r->channels;
    r->pcm.resize(count);
    for (size_t i = 0; i < count; ++i) {
        float f = samples[i];
        f = f > 1.f ? 1.f : (f < -1.f ? -1.f : f);
        r->pcm[i] = (int16_t)(f * 32767.f);
    }
    const DWORD bytes = (DWORD)(count * 2);
    LONGLONG t = ptsUs * 10;
    if (t <= r->lastAudioTime) t = r->lastAudioTime + 1;

    IMFMediaBuffer* buf = nullptr;
    IMFSample* sample = nullptr;
    BYTE* dst = nullptr;
    HRESULT hr = MFCreateMemoryBuffer(bytes, &buf);
    if (SUCCEEDED(hr)) hr = buf->Lock(&dst, nullptr, nullptr);
    if (SUCCEEDED(hr)) {
        memcpy(dst, r->pcm.data(), bytes);
        buf->Unlock();
        hr = buf->SetCurrentLength(bytes);
    }
    if (SUCCEEDED(hr)) hr = MFCreateSample(&sample);
    if (SUCCEEDED(hr)) hr = sample->AddBuffer(buf);
    if (SUCCEEDED(hr)) hr = sample->SetSampleTime(t);
    if (SUCCEEDED(hr)) hr = sample->SetSampleDuration((LONGLONG)frames * 10000000LL / r->sampleRate);
    if (SUCCEEDED(hr)) hr = r->writer->WriteSample(r->audioStream, sample);
    SafeRelease(sample);
    SafeRelease(buf);
    if (FAILED(hr)) {
        SetError("WriteSample(audio) failed", hr);
        return -3;
    }
    r->lastAudioTime = t;
    return 0;
}

GR_API int GameRec_Close(void* handle) {
    Recorder* r = static_cast<Recorder*>(handle);
    if (!r) return -1;
    int result = 0;
    if (r->writer) {
        if (!r->wroteVideo) {
            SetErrorText("no video frames were written");
            result = -4;
        }
        HRESULT hr = r->writer->Finalize();
        if (FAILED(hr) && result == 0) {
            SetError("IMFSinkWriter::Finalize failed", hr);
            result = -3;
        }
    }
    std::wstring path = r->path;
    Cleanup(r);
    if (result != 0) DeleteFileW(path.c_str());
    return result;
}

GR_API const char* GameRec_GetLastError() {
    return g_lastError;
}
