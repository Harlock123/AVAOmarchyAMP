/*
 * avashim: the few calls AVAOmarchyAMP needs from FFmpeg, with nothing but plain C types at the edge,
 * so the C# side never depends on the layout of FFmpeg's structs (which changes between versions).
 *
 * The app does all networking itself and hands FFmpeg bytes through a read callback (and a seek
 * callback, for files); FFmpeg demuxes and decodes, and libswresample turns whatever comes out into
 * interleaved 32-bit float stereo at 44.1 kHz.
 *
 * Built into one library with a minimal, LGPL, audio-only FFmpeg (see build.sh); only ava_* is exported.
 */
#include <libavformat/avformat.h>
#include <libavcodec/avcodec.h>
#include <libavutil/audio_fifo.h>
#include <libavutil/channel_layout.h>
#include <libavutil/opt.h>
#include <libswresample/swresample.h>
#include <stdio.h>
#include <string.h>

#if defined(_WIN32)
#define AVA_EXPORT __declspec(dllexport)
#else
#define AVA_EXPORT __attribute__((visibility("default")))
#endif

#define AVA_ABI 1
#define OUT_RATE 44100
#define OUT_CHANNELS 2
#define IO_BUFFER (64 * 1024)
#define MAX_BAD_PACKETS 500

/* read: bytes into buf, 0 at the end, negative on error. seek: like lseek (whence 0/1/2), or 0x10000 for the size; -1 if it can't. */
typedef int (*ava_read_fn)(void *opaque, uint8_t *buf, int size);
typedef int64_t (*ava_seek_fn)(void *opaque, int64_t offset, int whence);

typedef struct ava {
    ava_read_fn read;
    ava_seek_fn seek;
    void *opaque;
    AVIOContext *io;
    AVFormatContext *format;
    AVCodecContext *codec;
    SwrContext *swr;
    AVAudioFifo *fifo;
    AVPacket *packet;
    AVFrame *frame;
    int stream;
    int in_rate, in_format;
    AVChannelLayout in_layout;
    int draining;   /* the demuxer ended: the decoder is being flushed */
    int finished;   /* everything has come out */
    int bad_packets;
    int64_t skip_to; /* after a seek: drop samples before this, in output frames; -1 when not skipping */
    char codec_name[32];
    char error[256];
} ava;

static int on_read(void *opaque, uint8_t *buf, int size)
{
    ava *a = opaque;
    int n = a->read(a->opaque, buf, size);
    if (n == 0) return AVERROR_EOF;
    if (n < 0) return AVERROR(EIO);
    return n;
}

static int64_t on_seek(void *opaque, int64_t offset, int whence)
{
    ava *a = opaque;
    int64_t r = a->seek(a->opaque, offset, whence & ~AVSEEK_FORCE);
    return r < 0 ? AVERROR(EIO) : r;
}

static void set_error(ava *a, const char *what, int code)
{
    char why[128] = "";
    if (code < 0) av_strerror(code, why, sizeof why);
    snprintf(a->error, sizeof a->error, code < 0 ? "%s: %s" : "%s", what, why);
}

AVA_EXPORT int ava_abi(void) { return AVA_ABI; }

/* FFmpeg's own version, for --version and the log ("9.1"). */
AVA_EXPORT const char *ava_ffmpeg_version(void) { return av_version_info(); }

AVA_EXPORT void ava_close(ava *a);

/*
 * Opens a stream. format_hint names an FFmpeg demuxer ("aac", "ogg", "mpegts"...) to skip probing,
 * or NULL. seek is NULL for a live stream. On failure returns NULL with the reason in error.
 */
AVA_EXPORT ava *ava_open(ava_read_fn read, ava_seek_fn seek, void *opaque, const char *format_hint, char *error, int error_size)
{
    av_log_set_level(AV_LOG_QUIET);
    ava *a = av_mallocz(sizeof *a);
    if (!a) { snprintf(error, error_size, "Out of memory."); return NULL; }
    a->read = read;
    a->seek = seek;
    a->opaque = opaque;
    a->stream = -1;
    a->skip_to = -1;

    uint8_t *buffer = av_malloc(IO_BUFFER);
    a->io = buffer ? avio_alloc_context(buffer, IO_BUFFER, 0, a, on_read, NULL, seek ? on_seek : NULL) : NULL;
    a->format = avformat_alloc_context();
    a->packet = av_packet_alloc();
    a->frame = av_frame_alloc();
    a->fifo = av_audio_fifo_alloc(AV_SAMPLE_FMT_FLT, OUT_CHANNELS, 8192);
    if (!a->io || !a->format || !a->packet || !a->frame || !a->fifo) {
        if (!a->io) av_free(buffer);
        snprintf(error, error_size, "Out of memory.");
        ava_close(a);
        return NULL;
    }
    a->io->seekable = seek ? AVIO_SEEKABLE_NORMAL : 0;
    a->format->pb = a->io;
    a->format->flags |= AVFMT_FLAG_CUSTOM_IO;
    if (!seek) {
        /* A station: decide quickly from what has arrived, rather than waiting for seconds of it. */
        a->format->probesize = 256 * 1024;
        a->format->max_analyze_duration = 2 * AV_TIME_BASE;
    }

    const AVInputFormat *hint = format_hint && *format_hint ? av_find_input_format(format_hint) : NULL;
    int r = avformat_open_input(&a->format, "", hint, NULL);
    if (r < 0) {
        a->format = NULL; /* freed by avformat_open_input */
        set_error(a, "Not audio this player can read", r);
        snprintf(error, error_size, "%s", a->error);
        ava_close(a);
        return NULL;
    }
    r = avformat_find_stream_info(a->format, NULL);
    if (r < 0) {
        set_error(a, "Couldn't make sense of the stream", r);
        goto failed;
    }
    const AVCodec *decoder = NULL;
    a->stream = av_find_best_stream(a->format, AVMEDIA_TYPE_AUDIO, -1, -1, &decoder, 0);
    if (a->stream < 0 || !decoder) {
        set_error(a, a->stream == AVERROR_DECODER_NOT_FOUND ? "This player can't decode that kind of audio" : "There's no audio in it", -1);
        goto failed;
    }
    for (unsigned i = 0; i < a->format->nb_streams; i++)
        if ((int)i != a->stream) a->format->streams[i]->discard = AVDISCARD_ALL;

    AVStream *stream = a->format->streams[a->stream];
    a->codec = avcodec_alloc_context3(decoder);
    if (!a->codec || (r = avcodec_parameters_to_context(a->codec, stream->codecpar)) < 0) {
        set_error(a, "Out of memory", r);
        goto failed;
    }
    a->codec->pkt_timebase = stream->time_base;
    if ((r = avcodec_open2(a->codec, decoder, NULL)) < 0) {
        set_error(a, "The decoder wouldn't start", r);
        goto failed;
    }
    snprintf(a->codec_name, sizeof a->codec_name, "%s", decoder->name);
    return a;

failed:
    snprintf(error, error_size, "%s", a->error);
    ava_close(a);
    return NULL;
}

/* (Re)builds the resampler for the frame's format: a station may switch (an HLS discontinuity, HE-AAC's real rate). */
static int ensure_resampler(ava *a, const AVFrame *f)
{
    if (a->swr && f->sample_rate == a->in_rate && f->format == a->in_format && !av_channel_layout_compare(&f->ch_layout, &a->in_layout))
        return 0;
    if (a->swr) {
        /* Keep what the old one still held. */
        swr_free(&a->swr);
    }
    AVChannelLayout out = AV_CHANNEL_LAYOUT_STEREO;
    AVChannelLayout in;
    if (f->ch_layout.order == AV_CHANNEL_ORDER_UNSPEC)
        av_channel_layout_default(&in, f->ch_layout.nb_channels);
    else if (av_channel_layout_copy(&in, &f->ch_layout) < 0)
        return AVERROR(ENOMEM);
    int r = swr_alloc_set_opts2(&a->swr, &out, AV_SAMPLE_FMT_FLT, OUT_RATE, &in, f->format, f->sample_rate, 0, NULL);
    av_channel_layout_uninit(&in);
    if (r < 0 || (r = swr_init(a->swr)) < 0) {
        swr_free(&a->swr);
        return r < 0 ? r : AVERROR(EINVAL);
    }
    a->in_rate = f->sample_rate;
    a->in_format = f->format;
    av_channel_layout_uninit(&a->in_layout);
    av_channel_layout_copy(&a->in_layout, &f->ch_layout);
    return 0;
}

/* Converts a frame (or, with NULL, whatever the resampler still holds) into the fifo. */
static int convert(ava *a, const AVFrame *f)
{
    if (!a->swr) return 0;
    int in = f ? f->nb_samples : 0;
    int room = swr_get_out_samples(a->swr, in);
    if (room <= 0) return 0;
    uint8_t *out = NULL;
    int r = av_samples_alloc(&out, NULL, OUT_CHANNELS, room, AV_SAMPLE_FMT_FLT, 0);
    if (r < 0) return r;
    int made = swr_convert(a->swr, &out, room, f ? (const uint8_t **)f->extended_data : NULL, in);
    if (made > 0) {
        int skip = 0;
        if (a->skip_to >= 0 && f && f->best_effort_timestamp != AV_NOPTS_VALUE) {
            AVRational tb = a->format->streams[a->stream]->time_base;
            int64_t at = av_rescale_q(f->best_effort_timestamp, tb, (AVRational){1, OUT_RATE});
            if (at + made <= a->skip_to) skip = made;
            else if (at < a->skip_to) skip = (int)(a->skip_to - at);
            if (at + made > a->skip_to) a->skip_to = -1;
        } else {
            a->skip_to = -1;
        }
        if (made > skip) {
            float *start = (float *)out + (size_t)skip * OUT_CHANNELS;
            void *planes[1] = { start };
            if (av_audio_fifo_write(a->fifo, planes, made - skip) < made - skip) r = AVERROR(ENOMEM);
        }
    }
    av_freep(&out);
    return made < 0 ? made : (r < 0 ? r : 0);
}

/* Moves the pipeline along until there's something in the fifo or it has all come out. 0, or an error. */
static int pump(ava *a)
{
    while (av_audio_fifo_size(a->fifo) == 0 && !a->finished) {
        int r = avcodec_receive_frame(a->codec, a->frame);
        if (r == 0) {
            int s = ensure_resampler(a, a->frame);
            if (s < 0) { av_frame_unref(a->frame); set_error(a, "Couldn't convert the audio", s); return s; }
            s = convert(a, a->frame);
            av_frame_unref(a->frame);
            if (s < 0) { set_error(a, "Couldn't convert the audio", s); return s; }
            continue;
        }
        if (r == AVERROR_EOF) {
            convert(a, NULL);
            a->finished = 1;
            break;
        }
        if (r != AVERROR(EAGAIN)) {
            /* A broken frame: skip it, as a radio should. */
            if (++a->bad_packets > MAX_BAD_PACKETS) { set_error(a, "The audio is too damaged to play", r); return r; }
            continue;
        }
        if (a->draining) { a->finished = 1; break; }

        r = av_read_frame(a->format, a->packet);
        if (r == AVERROR(EAGAIN)) continue;
        if (r < 0) {
            /* The end, or the app's read failing (the connection dropped): the second is an error. */
            int io = a->format->pb ? a->format->pb->error : 0;
            if (r != AVERROR_EOF || (io < 0 && io != AVERROR_EOF)) {
                set_error(a, "The stream broke off", r);
                return r;
            }
            a->draining = 1;
            avcodec_send_packet(a->codec, NULL);
            continue;
        }
        if (a->packet->stream_index == a->stream) {
            r = avcodec_send_packet(a->codec, a->packet);
            if (r == 0) a->bad_packets = 0;
            else if (r != AVERROR(EAGAIN) && ++a->bad_packets > MAX_BAD_PACKETS) {
                av_packet_unref(a->packet);
                set_error(a, "The audio is too damaged to play", r);
                return r;
            }
        }
        av_packet_unref(a->packet);
    }
    return 0;
}

/* Up to frames frames of 44.1 kHz float stereo into out: how many, 0 at the end, negative on error (ava_error says why). */
AVA_EXPORT int ava_read(ava *a, float *out, int frames)
{
    if (!a || frames <= 0) return 0;
    int r = pump(a);
    if (r < 0) return r;
    int have = av_audio_fifo_size(a->fifo);
    if (have > frames) have = frames;
    if (have <= 0) return 0;
    void *planes[1] = { out };
    return av_audio_fifo_read(a->fifo, planes, have);
}

/* Seeks to a time (files only). 0, or an error. */
AVA_EXPORT int ava_seek(ava *a, double seconds)
{
    if (!a || !a->seek) return AVERROR(ENOSYS);
    if (seconds < 0) seconds = 0;
    int64_t ts = (int64_t)(seconds * AV_TIME_BASE);
    int r = avformat_seek_file(a->format, -1, INT64_MIN, ts, ts, 0);
    if (r < 0) r = av_seek_frame(a->format, -1, ts, AVSEEK_FLAG_BACKWARD);
    if (r < 0) { set_error(a, "Couldn't seek", r); return r; }
    avcodec_flush_buffers(a->codec);
    if (a->swr) swr_free(&a->swr);
    av_audio_fifo_reset(a->fifo);
    a->draining = a->finished = 0;
    a->bad_packets = 0;
    a->skip_to = (int64_t)(seconds * OUT_RATE);
    return 0;
}

/* The length in seconds, or 0 when unknown (a station). */
AVA_EXPORT double ava_duration(ava *a)
{
    if (!a || !a->format || a->format->duration == AV_NOPTS_VALUE || a->format->duration <= 0) return 0;
    return a->format->duration / (double)AV_TIME_BASE;
}

/* The decoder's name ("aac", "opus", "flac"). */
AVA_EXPORT const char *ava_codec(ava *a) { return a ? a->codec_name : ""; }

/* The input's channels and rate, and its bit rate in kbps (0 if unknown). */
AVA_EXPORT int ava_channels(ava *a) { return a && a->codec ? a->codec->ch_layout.nb_channels : 0; }
AVA_EXPORT int ava_sample_rate(ava *a) { return a && a->codec ? a->codec->sample_rate : 0; }
AVA_EXPORT int ava_bit_rate(ava *a)
{
    if (!a || !a->format) return 0;
    int64_t bps = a->codec && a->codec->bit_rate > 0 ? a->codec->bit_rate : a->format->bit_rate;
    return bps > 0 ? (int)(bps / 1000) : 0;
}

AVA_EXPORT const char *ava_error(ava *a) { return a ? a->error : ""; }

AVA_EXPORT void ava_close(ava *a)
{
    if (!a) return;
    avcodec_free_context(&a->codec);
    if (a->format) avformat_close_input(&a->format);
    if (a->io) {
        av_freep(&a->io->buffer);
        avio_context_free(&a->io);
    }
    swr_free(&a->swr);
    if (a->fifo) av_audio_fifo_free(a->fifo);
    av_packet_free(&a->packet);
    av_frame_free(&a->frame);
    av_channel_layout_uninit(&a->in_layout);
    av_free(a);
}
