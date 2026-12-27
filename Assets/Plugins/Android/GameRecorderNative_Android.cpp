// GameRecorder - Android hardware encoder (NDK AMediaCodec + AMediaMuxer, API 21+).
// libmediandk.so is loaded with dlopen so no extra linker flags are needed when Unity
// compiles this file as an IL2CPP source plugin.
// All functions are called from a single encoder thread owned by the C# side.

#include <dlfcn.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <sys/types.h>
#include <string>
#include <vector>

#define GR_API extern "C" __attribute__((visibility("default")))

namespace {

typedef int32_t media_status_t;
struct AMediaCodec;
struct AMediaFormat;
struct AMediaMuxer;
struct ANativeWindow;
struct AMediaCrypto;

// Same layout as AMediaCodecBufferInfo
struct GRBufferInfo {
    int32_t offset;
    int32_t size;
    int64_t presentationTimeUs;
    uint32_t flags;
};

const uint32_t kConfigureFlagEncode = 1;
const uint32_t kBufferFlagCodecConfig = 2;
const uint32_t kBufferFlagEndOfStream = 4;
const ssize_t kInfoTryAgainLater = -1;
const ssize_t kInfoOutputFormatChanged = -2;
const ssize_t kInfoOutputBuffersChanged = -3;
const int kMuxerOutputMpeg4 = 0;
const int32_t kColorFormatYUV420Planar = 19;      // I420
const int32_t kColorFormatYUV420SemiPlanar = 21;  // NV12
const size_t kMaxPendingBytes = 64u * 1024u * 1024u;

char g_lastError[1024] = {0};

void SetError(const char* fmt, ...) {
    va_list args;
    va_start(args, fmt);
    vsnprintf(g_lastError, sizeof(g_lastError), fmt, args);
    va_end(args);
}

struct MediaNdk {
    bool loaded;
    AMediaCodec* (*codecCreateEncoderByType)(const char*);
    media_status_t (*codecConfigure)(AMediaCodec*, const AMediaFormat*, ANativeWindow*, AMediaCrypto*, uint32_t);
    media_status_t (*codecStart)(AMediaCodec*);
    media_status_t (*codecStop)(AMediaCodec*);
    media_status_t (*codecDelete)(AMediaCodec*);
    ssize_t (*codecDequeueInputBuffer)(AMediaCodec*, int64_t);
    uint8_t* (*codecGetInputBuffer)(AMediaCodec*, size_t, size_t*);
    media_status_t (*codecQueueInputBuffer)(AMediaCodec*, size_t, off_t, size_t, uint64_t, uint32_t);
    ssize_t (*codecDequeueOutputBuffer)(AMediaCodec*, GRBufferInfo*, int64_t);
    uint8_t* (*codecGetOutputBuffer)(AMediaCodec*, size_t, size_t*);
    AMediaFormat* (*codecGetOutputFormat)(AMediaCodec*);
    media_status_t (*codecReleaseOutputBuffer)(AMediaCodec*, size_t, bool);
    AMediaFormat* (*formatNew)();
    media_status_t (*formatDelete)(AMediaFormat*);
    void (*formatSetInt32)(AMediaFormat*, const char*, int32_t);
    void (*formatSetString)(AMediaFormat*, const char*, const char*);
    AMediaMuxer* (*muxerNew)(int, int);
    media_status_t (*muxerDelete)(AMediaMuxer*);
    ssize_t (*muxerAddTrack)(AMediaMuxer*, const AMediaFormat*);
    media_status_t (*muxerStart)(AMediaMuxer*);
    media_status_t (*muxerStop)(AMediaMuxer*);
    media_status_t (*muxerWriteSampleData)(AMediaMuxer*, size_t, const uint8_t*, const GRBufferInfo*);
};

MediaNdk g_ndk;
bool g_ndkTried = false;

template <typename T>
bool Sym(void* lib, const char* name, T& out) {
    out = reinterpret_cast<T>(dlsym(lib, name));
    if (!out) SetError("missing symbol %s in libmediandk.so", name);
    return out != nullptr;
}

bool LoadNdk() {
    if (g_ndkTried) return g_ndk.loaded;
    g_ndkTried = true;
    memset(&g_ndk, 0, sizeof(g_ndk));
    void* lib = dlopen("libmediandk.so", RTLD_NOW | RTLD_LOCAL);
    if (!lib) {
        const char* e = dlerror();
        SetError("dlopen libmediandk.so failed (Android 5.0+ required): %s", e ? e : "?");
        return false;
    }
    bool ok = true;
    ok = ok && Sym(lib, "AMediaCodec_createEncoderByType", g_ndk.codecCreateEncoderByType);
    ok = ok && Sym(lib, "AMediaCodec_configure", g_ndk.codecConfigure);
    ok = ok && Sym(lib, "AMediaCodec_start", g_ndk.codecStart);
    ok = ok && Sym(lib, "AMediaCodec_stop", g_ndk.codecStop);
    ok = ok && Sym(lib, "AMediaCodec_delete", g_ndk.codecDelete);
    ok = ok && Sym(lib, "AMediaCodec_dequeueInputBuffer", g_ndk.codecDequeueInputBuffer);
    ok = ok && Sym(lib, "AMediaCodec_getInputBuffer", g_ndk.codecGetInputBuffer);
    ok = ok && Sym(lib, "AMediaCodec_queueInputBuffer", g_ndk.codecQueueInputBuffer);
    ok = ok && Sym(lib, "AMediaCodec_dequeueOutputBuffer", g_ndk.codecDequeueOutputBuffer);
    ok = ok && Sym(lib, "AMediaCodec_getOutputBuffer", g_ndk.codecGetOutputBuffer);
    ok = ok && Sym(lib, "AMediaCodec_getOutputFormat", g_ndk.codecGetOutputFormat);
    ok = ok && Sym(lib, "AMediaCodec_releaseOutputBuffer", g_ndk.codecReleaseOutputBuffer);
    ok = ok && Sym(lib, "AMediaFormat_new", g_ndk.formatNew);
    ok = ok && Sym(lib, "AMediaFormat_delete", g_ndk.formatDelete);
    ok = ok && Sym(lib, "AMediaFormat_setInt32", g_ndk.formatSetInt32);
    ok = ok && Sym(lib, "AMediaFormat_setString", g_ndk.formatSetString);
    ok = ok && Sym(lib, "AMediaMuxer_new", g_ndk.muxerNew);
    ok = ok && Sym(lib, "AMediaMuxer_delete", g_ndk.muxerDelete);
    ok = ok && Sym(lib, "AMediaMuxer_addTrack", g_ndk.muxerAddTrack);
    ok = ok && Sym(lib, "AMediaMuxer_start", g_ndk.muxerStart);
    ok = ok && Sym(lib, "AMediaMuxer_stop", g_ndk.muxerStop);
    ok = ok && Sym(lib, "AMediaMuxer_writeSampleData", g_ndk.muxerWriteSampleData);
    g_ndk.loaded = ok;
    return ok;
}

struct Track {
    AMediaCodec* codec = nullptr;
    ssize_t muxIndex = -1;
    bool formatReady = false;
    bool eos = false;
    int64_t lastPts = -1;
};

struct Packet {
    int track;
    std::vector<uint8_t> data;
    GRBufferInfo info;
};

struct Recorder {
    std::string path;
    FILE* file = nullptr;
    AMediaMuxer* muxer = nullptr;
    bool muxerStarted = false;
    bool fatal = false;
    Track video;
    Track audio;
    bool hasAudio = false;
    int width = 0, height = 0, fps = 30, layout = 0;
    int sampleRate = 0, channels = 0;
    size_t frameBytes = 0;
    std::vector<Packet> pending;
    size_t pendingBytes = 0;
    std::vector<int16_t> pcm;
};

int32_t AvcLevelFor(int w, int h, int fps) {
    const int64_t mbs = (int64_t)((w + 15) / 16) * ((h + 15) / 16);
    const int64_t mbps = mbs * fps;
    if (mbps <= 245760 && mbs <= 8192) return 0x1000;  // 4.1
    if (mbps <= 522240 && mbs <= 8704) return 0x2000;  // 4.2
    if (mbps <= 983040 && mbs <= 36864) return 0x8000; // 5.1
    return 0x10000;                                     // 5.2
}

AMediaCodec* CreateVideoEncoder(const Recorder* r, const char* mime, int32_t colorFormat, bool full,
                                int bitrate, int gopSeconds) {
    AMediaCodec* codec = g_ndk.codecCreateEncoderByType(mime);
    if (!codec) return nullptr;
    AMediaFormat* f = g_ndk.formatNew();
    g_ndk.formatSetString(f, "mime", mime);
    g_ndk.formatSetInt32(f, "width", r->width);
    g_ndk.formatSetInt32(f, "height", r->height);
    g_ndk.formatSetInt32(f, "color-format", colorFormat);
    g_ndk.formatSetInt32(f, "bit-rate", bitrate);
    g_ndk.formatSetInt32(f, "frame-rate", r->fps);
    g_ndk.formatSetInt32(f, "i-frame-interval", gopSeconds);
    if (full) {
        g_ndk.formatSetInt32(f, "bitrate-mode", 1);    // VBR
        g_ndk.formatSetInt32(f, "priority", 0);        // realtime
        g_ndk.formatSetInt32(f, "color-standard", 1);  // BT.709
        g_ndk.formatSetInt32(f, "color-range", 2);     // limited
        g_ndk.formatSetInt32(f, "color-transfer", 3);  // SDR video
        if (strcmp(mime, "video/avc") == 0) {
            g_ndk.formatSetInt32(f, "profile", 0x08);  // AVCProfileHigh
            g_ndk.formatSetInt32(f, "level", AvcLevelFor(r->width, r->height, r->fps));
        }
    }
    media_status_t st = g_ndk.codecConfigure(codec, f, nullptr, nullptr, kConfigureFlagEncode);
    g_ndk.formatDelete(f);
    if (st != 0 || g_ndk.codecStart(codec) != 0) {
        g_ndk.codecDelete(codec);
        return nullptr;
    }
    return codec;
}

AMediaCodec* CreateAudioEncoder(int sampleRate, int channels, int bitrate) {
    AMediaCodec* codec = g_ndk.codecCreateEncoderByType("audio/mp4a-latm");
    if (!codec) return nullptr;
    AMediaFormat* f = g_ndk.formatNew();
    g_ndk.formatSetString(f, "mime", "audio/mp4a-latm");
    g_ndk.formatSetInt32(f, "sample-rate", sampleRate);
    g_ndk.formatSetInt32(f, "channel-count", channels);
    g_ndk.formatSetInt32(f, "bit-rate", bitrate);
    g_ndk.formatSetInt32(f, "aac-profile", 2);  // AAC LC
    g_ndk.formatSetInt32(f, "max-input-size", 16384);
    media_status_t st = g_ndk.codecConfigure(codec, f, nullptr, nullptr, kConfigureFlagEncode);
    g_ndk.formatDelete(f);
    if (st != 0 || g_ndk.codecStart(codec) != 0) {
        g_ndk.codecDelete(codec);
        return nullptr;
    }
    return codec;
}

void TryStartMuxer(Recorder* r) {
    if (r->muxerStarted || !r->video.formatReady) return;
    if (r->hasAudio && !r->audio.formatReady) return;
    if (g_ndk.muxerStart(r->muxer) != 0) {
        SetError("AMediaMuxer_start failed");
        r->fatal = true;
        return;
    }
    r->muxerStarted = true;
    for (size_t i = 0; i < r->pending.size(); ++i) {
        Packet& p = r->pending[i];
        const Track& t = p.track == 0 ? r->video : r->audio;
        if (t.muxIndex >= 0) g_ndk.muxerWriteSampleData(r->muxer, (size_t)t.muxIndex, p.data.data(), &p.info);
    }
    std::vector<Packet>().swap(r->pending);
    r->pendingBytes = 0;
}

void Drain(Recorder* r, Track& t, int trackId, bool untilEos) {
    if (!t.codec || t.eos) return;
    GRBufferInfo info;
    int idle = 0;
    for (;;) {
        ssize_t idx = g_ndk.codecDequeueOutputBuffer(t.codec, &info, untilEos ? 10000 : 0);
        if (idx == kInfoTryAgainLater) {
            if (!untilEos || ++idle > 300) break;  // wait up to ~3s for EOS
            continue;
        }
        if (idx == kInfoOutputFormatChanged) {
            AMediaFormat* fmt = g_ndk.codecGetOutputFormat(t.codec);
            if (fmt && !r->muxerStarted && t.muxIndex < 0) t.muxIndex = g_ndk.muxerAddTrack(r->muxer, fmt);
            if (fmt) g_ndk.formatDelete(fmt);
            if (t.muxIndex < 0) {
                SetError("AMediaMuxer_addTrack failed");
                r->fatal = true;
            } else {
                t.formatReady = true;
            }
            TryStartMuxer(r);
            continue;
        }
        if (idx == kInfoOutputBuffersChanged) continue;
        if (idx < 0) break;

        size_t cap = 0;
        uint8_t* buf = g_ndk.codecGetOutputBuffer(t.codec, (size_t)idx, &cap);
        const bool isConfig = (info.flags & kBufferFlagCodecConfig) != 0;  // already part of the track format
        if (!isConfig && info.size > 0 && buf) {
            if (r->muxerStarted) {
                g_ndk.muxerWriteSampleData(r->muxer, (size_t)t.muxIndex, buf, &info);
            } else if (r->pendingBytes + (size_t)info.size <= kMaxPendingBytes) {
                Packet p;
                p.track = trackId;
                p.data.assign(buf + info.offset, buf + info.offset + info.size);
                p.info = info;
                p.info.offset = 0;
                r->pendingBytes += (size_t)info.size;
                r->pending.push_back(std::move(p));
            }
        }
        g_ndk.codecReleaseOutputBuffer(t.codec, (size_t)idx, false);
        if (info.flags & kBufferFlagEndOfStream) {
            t.eos = true;
            break;
        }
    }
}

void SignalEos(Recorder* r, Track& t, int trackId) {
    if (!t.codec) return;
    for (int i = 0; i < 100; ++i) {
        ssize_t idx = g_ndk.codecDequeueInputBuffer(t.codec, 10000);
        if (idx >= 0) {
            uint64_t pts = t.lastPts < 0 ? 0 : (uint64_t)t.lastPts + 1;
            g_ndk.codecQueueInputBuffer(t.codec, (size_t)idx, 0, 0, pts, kBufferFlagEndOfStream);
            return;
        }
        Drain(r, t, trackId, false);
    }
}

void DestroyCodec(Track& t) {
    if (!t.codec) return;
    g_ndk.codecStop(t.codec);
    g_ndk.codecDelete(t.codec);
    t.codec = nullptr;
}

void Destroy(Recorder* r) {
    DestroyCodec(r->video);
    DestroyCodec(r->audio);
    if (r->muxer) g_ndk.muxerDelete(r->muxer);
    if (r->file) fclose(r->file);
    delete r;
}

}  // namespace

GR_API void* GameRec_Open(const char* utf8Path, int width, int height, int fps, int videoBitrate, int gopFrames,
                          int codec, int audioSampleRate, int audioChannels, int audioBitrate) {
    g_lastError[0] = 0;
    if (!LoadNdk()) return nullptr;
    if (!utf8Path || width < 16 || height < 16 || (width % 8) || (height % 4) || fps <= 0) {
        SetError("invalid arguments %dx%d@%d", width, height, fps);
        return nullptr;
    }
    Recorder* r = new Recorder();
    r->path = utf8Path;
    r->width = width;
    r->height = height;
    r->fps = fps;
    r->frameBytes = (size_t)width * (size_t)height * 3 / 2;
    const int gopSeconds = gopFrames > 0 ? (gopFrames + fps / 2) / fps : 2;

    struct Attempt { const char* mime; int32_t color; bool full; };
    std::vector<Attempt> attempts;
    if (codec == 1) {
        attempts.push_back({"video/hevc", kColorFormatYUV420SemiPlanar, true});
        attempts.push_back({"video/hevc", kColorFormatYUV420SemiPlanar, false});
    }
    attempts.push_back({"video/avc", kColorFormatYUV420SemiPlanar, true});
    attempts.push_back({"video/avc", kColorFormatYUV420SemiPlanar, false});
    attempts.push_back({"video/avc", kColorFormatYUV420Planar, true});
    attempts.push_back({"video/avc", kColorFormatYUV420Planar, false});

    for (size_t i = 0; i < attempts.size() && !r->video.codec; ++i) {
        r->video.codec = CreateVideoEncoder(r, attempts[i].mime, attempts[i].color, attempts[i].full, videoBitrate,
                                            gopSeconds < 1 ? 1 : gopSeconds);
        if (r->video.codec) r->layout = attempts[i].color == kColorFormatYUV420SemiPlanar ? 0 : 1;
    }
    if (!r->video.codec) {
        SetError("no hardware video encoder accepted %dx%d@%d", width, height, fps);
        Destroy(r);
        return nullptr;
    }

    if (audioSampleRate > 0 && (audioChannels == 1 || audioChannels == 2)) {
        r->audio.codec = CreateAudioEncoder(audioSampleRate, audioChannels, audioBitrate);
        r->hasAudio = r->audio.codec != nullptr;  // without AAC we still record video
        r->sampleRate = audioSampleRate;
        r->channels = audioChannels;
    }

    r->file = fopen(utf8Path, "w+b");
    if (!r->file) {
        SetError("cannot open output file");
        Destroy(r);
        return nullptr;
    }
    r->muxer = g_ndk.muxerNew(fileno(r->file), kMuxerOutputMpeg4);
    if (!r->muxer) {
        SetError("AMediaMuxer_new failed");
        Destroy(r);
        unlink(utf8Path);
        return nullptr;
    }
    return r;
}

GR_API int GameRec_GetInputLayout(void* handle) {
    Recorder* r = static_cast<Recorder*>(handle);
    return r ? r->layout : 0;
}

GR_API int GameRec_WriteVideo(void* handle, const uint8_t* data, int size, long long ptsUs) {
    Recorder* r = static_cast<Recorder*>(handle);
    if (!r || r->fatal) return -1;
    if (size < 0 || (size_t)size < r->frameBytes) {
        SetError("frame size mismatch");
        return -2;
    }
    if (ptsUs <= r->video.lastPts) return 1;

    ssize_t idx = g_ndk.codecDequeueInputBuffer(r->video.codec, 0);
    if (idx < 0) {
        Drain(r, r->video, 0, false);
        idx = g_ndk.codecDequeueInputBuffer(r->video.codec, 30000);
    }
    if (idx < 0) {
        Drain(r, r->video, 0, false);
        return 1;  // encoder busy: drop this frame
    }
    size_t cap = 0;
    uint8_t* in = g_ndk.codecGetInputBuffer(r->video.codec, (size_t)idx, &cap);
    if (!in || cap < r->frameBytes) {
        g_ndk.codecQueueInputBuffer(r->video.codec, (size_t)idx, 0, 0, (uint64_t)ptsUs, 0);
        SetError("encoder input buffer too small (%zu < %zu)", cap, r->frameBytes);
        r->fatal = true;
        return -3;
    }
    memcpy(in, data, r->frameBytes);
    if (g_ndk.codecQueueInputBuffer(r->video.codec, (size_t)idx, 0, r->frameBytes, (uint64_t)ptsUs, 0) != 0) {
        SetError("queueInputBuffer(video) failed");
        return -3;
    }
    r->video.lastPts = ptsUs;
    Drain(r, r->video, 0, false);
    if (r->hasAudio) Drain(r, r->audio, 1, false);
    return r->fatal ? -3 : 0;
}

GR_API int GameRec_WriteAudio(void* handle, const float* samples, int frames, long long ptsUs) {
    Recorder* r = static_cast<Recorder*>(handle);
    if (!r) return -1;
    if (!r->hasAudio || frames <= 0) return 0;
    if (r->fatal) return -1;

    const size_t count = (size_t)frames * (size_t)r->channels;
    r->pcm.resize(count);
    for (size_t i = 0; i < count; ++i) {
        float f = samples[i];
        f = f > 1.f ? 1.f : (f < -1.f ? -1.f : f);
        r->pcm[i] = (int16_t)(f * 32767.f);
    }
    const uint8_t* src = reinterpret_cast<const uint8_t*>(r->pcm.data());
    const size_t total = count * 2;
    const size_t frameSize = (size_t)r->channels * 2;
    size_t offset = 0;
    int64_t pts = ptsUs <= r->audio.lastPts ? r->audio.lastPts + 1 : ptsUs;
    int retries = 0;
    while (offset < total) {
        ssize_t idx = g_ndk.codecDequeueInputBuffer(r->audio.codec, 5000);
        if (idx < 0) {
            Drain(r, r->audio, 1, false);
            if (++retries > 40) return 1;  // drop the rest of this chunk
            continue;
        }
        size_t cap = 0;
        uint8_t* in = g_ndk.codecGetInputBuffer(r->audio.codec, (size_t)idx, &cap);
        size_t n = total - offset;
        if (n > cap) n = cap - (cap % frameSize);
        if (!in || n == 0) {
            g_ndk.codecQueueInputBuffer(r->audio.codec, (size_t)idx, 0, 0, (uint64_t)pts, 0);
            SetError("audio input buffer unusable");
            return -3;
        }
        memcpy(in, src + offset, n);
        g_ndk.codecQueueInputBuffer(r->audio.codec, (size_t)idx, 0, n, (uint64_t)pts, 0);
        r->audio.lastPts = pts;
        pts += (int64_t)(n / frameSize) * 1000000LL / r->sampleRate;
        offset += n;
    }
    Drain(r, r->audio, 1, false);
    return r->fatal ? -3 : 0;
}

GR_API int GameRec_Close(void* handle) {
    Recorder* r = static_cast<Recorder*>(handle);
    if (!r) return -1;
    int result = 0;

    SignalEos(r, r->video, 0);
    if (r->hasAudio) SignalEos(r, r->audio, 1);
    Drain(r, r->video, 0, true);
    if (r->hasAudio) Drain(r, r->audio, 1, true);

    // Audio never produced a format (very short clip): fall back to a video-only file.
    if (!r->muxerStarted && r->video.formatReady && r->hasAudio && !r->audio.formatReady) {
        r->hasAudio = false;
        TryStartMuxer(r);
    }

    if (r->muxerStarted) {
        if (g_ndk.muxerStop(r->muxer) != 0) {
            SetError("AMediaMuxer_stop failed");
            result = -3;
        }
    } else {
        SetError("no encoded data was written");
        result = -4;
    }
    std::string path = r->path;
    Destroy(r);
    if (result != 0) unlink(path.c_str());
    return result;
}

GR_API const char* GameRec_GetLastError() {
    return g_lastError;
}
