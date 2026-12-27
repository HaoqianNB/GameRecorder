// GameRecorder - Apple hardware encoder (AVAssetWriter / VideoToolbox), iOS, tvOS, visionOS and macOS.
// iOS/tvOS: Unity copies this file into the Xcode project automatically (DllImport "__Internal").
// macOS:    build GameRecorderNative.bundle with NativeSource/macOS/build_macos.sh.
// Compiles with and without ARC. All functions are called from one encoder thread.

#import <Foundation/Foundation.h>
#import <AVFoundation/AVFoundation.h>
#import <CoreMedia/CoreMedia.h>
#import <CoreVideo/CoreVideo.h>
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>
#include <vector>

#define GR_API extern "C" __attribute__((visibility("default")))

#if __has_feature(objc_arc)
#define GR_RELEASE_LOCAL(x) do { (x) = nil; } while (0)
#else
#define GR_RELEASE_LOCAL(x) do { [(x) release]; (x) = nil; } while (0)
#endif

static char g_grLastError[1024];

static void GRSetError(NSString* message)
{
    const char* s = message ? [message UTF8String] : NULL;
    snprintf(g_grLastError, sizeof(g_grLastError), "%s", s ? s : "unknown error");
}

@interface GRAppleRecorder : NSObject
{
@public
    AVAssetWriter* writer;
    AVAssetWriterInput* videoInput;
    AVAssetWriterInputPixelBufferAdaptor* adaptor;
    AVAssetWriterInput* audioInput;
    CMAudioFormatDescriptionRef audioFormat;
    int width, height, fps, sampleRate, channels;
    int64_t lastVideoPts, lastAudioPts, videoFrames;
    std::vector<int16_t> pcm;
}
@end

@implementation GRAppleRecorder
- (instancetype)init
{
    if ((self = [super init])) { lastVideoPts = -1; lastAudioPts = -1; videoFrames = 0; }
    return self;
}
- (void)dealloc
{
    if (audioFormat) { CFRelease(audioFormat); audioFormat = NULL; }
#if !__has_feature(objc_arc)
    [adaptor release];
    [videoInput release];
    [audioInput release];
    [writer release];
    [super dealloc];
#endif
}
@end

static NSDictionary* GRVideoSettings(int width, int height, int fps, int bitrate, int gop, BOOL hevc)
{
    NSString* codecType = nil;
    if (@available(iOS 11.0, tvOS 11.0, macOS 10.13, *)) {
        codecType = hevc ? AVVideoCodecTypeHEVC : AVVideoCodecTypeH264;
    } else {
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
        codecType = AVVideoCodecH264;
#pragma clang diagnostic pop
        hevc = NO;
    }
    NSMutableDictionary* comp = [NSMutableDictionary dictionary];
    comp[AVVideoAverageBitRateKey] = @(bitrate);
    comp[AVVideoMaxKeyFrameIntervalKey] = @(gop);
    comp[AVVideoExpectedSourceFrameRateKey] = @(fps);
    if (!hevc) comp[AVVideoProfileLevelKey] = AVVideoProfileLevelH264HighAutoLevel;

    NSMutableDictionary* s = [NSMutableDictionary dictionary];
    s[AVVideoCodecKey] = codecType;
    s[AVVideoWidthKey] = @(width);
    s[AVVideoHeightKey] = @(height);
    s[AVVideoCompressionPropertiesKey] = comp;
    if (@available(iOS 10.0, tvOS 10.0, macOS 10.12, *)) {
        s[AVVideoColorPropertiesKey] = @{
            AVVideoColorPrimariesKey : AVVideoColorPrimaries_ITU_R_709_2,
            AVVideoTransferFunctionKey : AVVideoTransferFunction_ITU_R_709_2,
            AVVideoYCbCrMatrixKey : AVVideoYCbCrMatrix_ITU_R_709_2
        };
    }
    return s;
}

static BOOL GRWaitReady(AVAssetWriterInput* input, int maxMs)
{
    for (int i = 0; i < maxMs; ++i) {
        if (input.readyForMoreMediaData) return YES;
        usleep(1000);
    }
    return input.readyForMoreMediaData;
}

GR_API void* GameRec_Open(const char* utf8Path, int width, int height, int fps, int videoBitrate, int gopFrames,
                          int codec, int audioSampleRate, int audioChannels, int audioBitrate)
{
    @autoreleasepool {
        g_grLastError[0] = 0;
        if (!utf8Path || width < 16 || height < 16 || fps <= 0) { GRSetError(@"invalid arguments"); return NULL; }

        NSString* path = [NSString stringWithUTF8String:utf8Path];
        [[NSFileManager defaultManager] removeItemAtPath:path error:nil];
        NSURL* url = [NSURL fileURLWithPath:path];

        GRAppleRecorder* r = [[GRAppleRecorder alloc] init];
        r->width = width; r->height = height; r->fps = fps;

        NSError* error = nil;
        r->writer = [[AVAssetWriter alloc] initWithURL:url fileType:AVFileTypeMPEG4 error:&error];
        if (!r->writer) {
            GRSetError([NSString stringWithFormat:@"AVAssetWriter init failed: %@", error.localizedDescription]);
            GR_RELEASE_LOCAL(r);
            return NULL;
        }
        r->writer.shouldOptimizeForNetworkUse = NO;

        NSDictionary* vs = GRVideoSettings(width, height, fps, videoBitrate, gopFrames, codec == 1);
        if (codec == 1 && ![r->writer canApplyOutputSettings:vs forMediaType:AVMediaTypeVideo])
            vs = GRVideoSettings(width, height, fps, videoBitrate, gopFrames, NO);  // HEVC unsupported -> H.264
        if (![r->writer canApplyOutputSettings:vs forMediaType:AVMediaTypeVideo]) {
            GRSetError([NSString stringWithFormat:@"video settings rejected (%dx%d)", width, height]);
            GR_RELEASE_LOCAL(r);
            return NULL;
        }

        r->videoInput = [[AVAssetWriterInput alloc] initWithMediaType:AVMediaTypeVideo outputSettings:vs];
        r->videoInput.expectsMediaDataInRealTime = YES;
        NSDictionary* pbAttrs = @{
            (__bridge NSString*)kCVPixelBufferPixelFormatTypeKey : @(kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange),
            (__bridge NSString*)kCVPixelBufferWidthKey : @(width),
            (__bridge NSString*)kCVPixelBufferHeightKey : @(height),
            (__bridge NSString*)kCVPixelBufferIOSurfacePropertiesKey : @{}
        };
        r->adaptor = [[AVAssetWriterInputPixelBufferAdaptor alloc] initWithAssetWriterInput:r->videoInput
                                                                sourcePixelBufferAttributes:pbAttrs];
        if (![r->writer canAddInput:r->videoInput]) {
            GRSetError(@"cannot add video input");
            GR_RELEASE_LOCAL(r);
            return NULL;
        }
        [r->writer addInput:r->videoInput];

        if (audioSampleRate > 0 && (audioChannels == 1 || audioChannels == 2)) {
            AudioChannelLayout layout;
            memset(&layout, 0, sizeof(layout));
            layout.mChannelLayoutTag = audioChannels == 1 ? kAudioChannelLayoutTag_Mono : kAudioChannelLayoutTag_Stereo;
            NSDictionary* as = @{
                AVFormatIDKey : @(kAudioFormatMPEG4AAC),
                AVSampleRateKey : @(audioSampleRate),
                AVNumberOfChannelsKey : @(audioChannels),
                AVEncoderBitRateKey : @(audioBitrate),
                AVChannelLayoutKey : [NSData dataWithBytes:&layout length:sizeof(layout)]
            };
            AVAssetWriterInput* ai = [[AVAssetWriterInput alloc] initWithMediaType:AVMediaTypeAudio outputSettings:as];
            ai.expectsMediaDataInRealTime = YES;

            AudioStreamBasicDescription asbd;
            memset(&asbd, 0, sizeof(asbd));
            asbd.mSampleRate = audioSampleRate;
            asbd.mFormatID = kAudioFormatLinearPCM;
            asbd.mFormatFlags = kAudioFormatFlagIsSignedInteger | kAudioFormatFlagIsPacked;
            asbd.mBytesPerPacket = (UInt32)(audioChannels * 2);
            asbd.mFramesPerPacket = 1;
            asbd.mBytesPerFrame = (UInt32)(audioChannels * 2);
            asbd.mChannelsPerFrame = (UInt32)audioChannels;
            asbd.mBitsPerChannel = 16;
            OSStatus st = CMAudioFormatDescriptionCreate(kCFAllocatorDefault, &asbd, 0, NULL, 0, NULL, NULL, &r->audioFormat);

            if (st == noErr && [r->writer canAddInput:ai]) {
                [r->writer addInput:ai];
                r->audioInput = ai;  // ownership moves to the recorder
                r->sampleRate = audioSampleRate;
                r->channels = audioChannels;
            } else {
                GR_RELEASE_LOCAL(ai);  // record video only
            }
        }

        if (![r->writer startWriting]) {
            GRSetError([NSString stringWithFormat:@"startWriting failed: %@", r->writer.error.localizedDescription]);
            GR_RELEASE_LOCAL(r);
            return NULL;
        }
        [r->writer startSessionAtSourceTime:kCMTimeZero];

        void* handle = (void*)CFBridgingRetain(r);
#if !__has_feature(objc_arc)
        [r release];
#endif
        return handle;
    }
}

GR_API int GameRec_GetInputLayout(void* handle)
{
    (void)handle;
    return 0;  // NV12
}

GR_API int GameRec_WriteVideo(void* handle, const uint8_t* data, int size, long long ptsUs)
{
    @autoreleasepool {
        GRAppleRecorder* r = (__bridge GRAppleRecorder*)handle;
        if (!r) return -1;
        if (r->writer.status != AVAssetWriterStatusWriting) {
            GRSetError([NSString stringWithFormat:@"writer not writing: %@", r->writer.error.localizedDescription]);
            return -3;
        }
        const int w = r->width, h = r->height;
        if (size < w * h * 3 / 2) { GRSetError(@"frame size mismatch"); return -2; }
        if (ptsUs <= r->lastVideoPts) return 1;
        if (!GRWaitReady(r->videoInput, 30)) return 1;  // encoder busy: drop

        CVPixelBufferRef pb = NULL;
        CVPixelBufferPoolRef pool = r->adaptor.pixelBufferPool;
        CVReturn cr = pool ? CVPixelBufferPoolCreatePixelBuffer(kCFAllocatorDefault, pool, &pb)
                           : CVPixelBufferCreate(kCFAllocatorDefault, (size_t)w, (size_t)h,
                                                 kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange, NULL, &pb);
        if (cr != kCVReturnSuccess || !pb) { GRSetError(@"cannot allocate pixel buffer"); return 1; }

        CVPixelBufferLockBaseAddress(pb, 0);
        uint8_t* yDst = (uint8_t*)CVPixelBufferGetBaseAddressOfPlane(pb, 0);
        uint8_t* uvDst = (uint8_t*)CVPixelBufferGetBaseAddressOfPlane(pb, 1);
        const size_t yStride = CVPixelBufferGetBytesPerRowOfPlane(pb, 0);
        const size_t uvStride = CVPixelBufferGetBytesPerRowOfPlane(pb, 1);
        const uint8_t* ySrc = data;
        const uint8_t* uvSrc = data + (size_t)w * h;
        for (int y = 0; y < h; ++y) memcpy(yDst + y * yStride, ySrc + (size_t)y * w, (size_t)w);
        for (int y = 0; y < h / 2; ++y) memcpy(uvDst + y * uvStride, uvSrc + (size_t)y * w, (size_t)w);
        CVPixelBufferUnlockBaseAddress(pb, 0);

        CVBufferSetAttachment(pb, kCVImageBufferYCbCrMatrixKey, kCVImageBufferYCbCrMatrix_ITU_R_709_2, kCVAttachmentMode_ShouldPropagate);
        CVBufferSetAttachment(pb, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_709_2, kCVAttachmentMode_ShouldPropagate);
        CVBufferSetAttachment(pb, kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_ITU_R_709_2, kCVAttachmentMode_ShouldPropagate);

        BOOL ok = [r->adaptor appendPixelBuffer:pb withPresentationTime:CMTimeMake(ptsUs, 1000000)];
        CVPixelBufferRelease(pb);
        if (!ok) {
            GRSetError([NSString stringWithFormat:@"appendPixelBuffer failed: %@", r->writer.error.localizedDescription]);
            return -3;
        }
        r->lastVideoPts = ptsUs;
        r->videoFrames++;
        return 0;
    }
}

GR_API int GameRec_WriteAudio(void* handle, const float* samples, int frames, long long ptsUs)
{
    @autoreleasepool {
        GRAppleRecorder* r = (__bridge GRAppleRecorder*)handle;
        if (!r) return -1;
        if (!r->audioInput || frames <= 0) return 0;
        if (r->writer.status != AVAssetWriterStatusWriting) return -3;

        const size_t count = (size_t)frames * (size_t)r->channels;
        r->pcm.resize(count);
        for (size_t i = 0; i < count; ++i) {
            float f = samples[i];
            f = f > 1.f ? 1.f : (f < -1.f ? -1.f : f);
            r->pcm[i] = (int16_t)(f * 32767.f);
        }
        const size_t bytes = count * 2;

        CMBlockBufferRef block = NULL;
        OSStatus st = CMBlockBufferCreateWithMemoryBlock(kCFAllocatorDefault, NULL, bytes, kCFAllocatorDefault, NULL, 0,
                                                         bytes, kCMBlockBufferAssureMemoryNowFlag, &block);
        if (st != noErr || !block) return 1;
        CMBlockBufferReplaceDataBytes(r->pcm.data(), block, 0, bytes);

        int64_t sampleTime = (int64_t)llround((double)ptsUs * r->sampleRate / 1000000.0);
        if (sampleTime <= r->lastAudioPts) sampleTime = r->lastAudioPts + 1;
        CMSampleBufferRef sb = NULL;
        st = CMAudioSampleBufferCreateReadyWithPacketDescriptions(kCFAllocatorDefault, block, r->audioFormat,
                                                                   (CMItemCount)frames,
                                                                   CMTimeMake(sampleTime, r->sampleRate), NULL, &sb);
        CFRelease(block);
        if (st != noErr || !sb) return 1;

        int rc = 1;
        if (GRWaitReady(r->audioInput, 50)) {
            rc = [r->audioInput appendSampleBuffer:sb] ? 0 : -3;
            if (rc == 0) r->lastAudioPts = sampleTime + frames - 1;
            else GRSetError([NSString stringWithFormat:@"append audio failed: %@", r->writer.error.localizedDescription]);
        }
        CFRelease(sb);
        return rc;
    }
}

GR_API int GameRec_Close(void* handle)
{
    @autoreleasepool {
        GRAppleRecorder* r = (__bridge GRAppleRecorder*)handle;
        if (!r) return -1;
        int result = 0;
        if (r->videoFrames == 0) {
            GRSetError(@"no video frames were written");
            [r->writer cancelWriting];
            result = -4;
        } else if (r->writer.status == AVAssetWriterStatusWriting) {
            [r->videoInput markAsFinished];
            if (r->audioInput) [r->audioInput markAsFinished];
            dispatch_semaphore_t sem = dispatch_semaphore_create(0);
            [r->writer finishWritingWithCompletionHandler:^{ dispatch_semaphore_signal(sem); }];
            dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, (int64_t)(20 * NSEC_PER_SEC)));
#if !__has_feature(objc_arc)
            dispatch_release(sem);
#endif
            if (r->writer.status != AVAssetWriterStatusCompleted) {
                GRSetError([NSString stringWithFormat:@"finishWriting failed: %@", r->writer.error.localizedDescription]);
                result = -3;
            }
        } else {
            GRSetError([NSString stringWithFormat:@"writer failed: %@", r->writer.error.localizedDescription]);
            result = -3;
        }
        NSString* path = r->writer.outputURL.path;
        if (result != 0 && path) [[NSFileManager defaultManager] removeItemAtPath:path error:nil];
        CFBridgingRelease(handle);
        return result;
    }
}

GR_API const char* GameRec_GetLastError()
{
    return g_grLastError;
}
