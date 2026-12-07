// Window capture for edge detection: copies one Hyprland window's contents (without the
// overlay or other windows on top) into shared memory via hyprland_toplevel_export_v1.
//
// Uses its own Wayland connection so a capture, which completes on the compositor's next
// render, never blocks the overlay's event loop. Meant to be driven from one background
// thread; the context is not thread-safe.
#define _GNU_SOURCE
#include <errno.h>
#include <poll.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>
#include <wayland-client.h>

#include "hyprland-toplevel-export-v1-client-protocol.h"

struct sc_ctx {
    struct wl_display *display;
    struct wl_registry *registry;
    struct wl_shm *shm;
    struct hyprland_toplevel_export_manager_v1 *manager;

    // Reused shm buffer, grown on demand.
    struct wl_buffer *buffer;
    void *data;
    size_t size;
    int width, height, stride;
    uint32_t format;

    // Per-capture state, filled by the frame listener.
    int have_buffer, buffer_done, ready, failed;
    uint32_t want_format, want_width, want_height, want_stride, flags;
};

static void registry_global(void *data, struct wl_registry *registry, uint32_t name,
                            const char *interface, uint32_t version) {
    struct sc_ctx *ctx = data;
    if (strcmp(interface, wl_shm_interface.name) == 0) {
        ctx->shm = wl_registry_bind(registry, name, &wl_shm_interface, 1);
    } else if (strcmp(interface, hyprland_toplevel_export_manager_v1_interface.name) == 0) {
        ctx->manager = wl_registry_bind(registry, name, &hyprland_toplevel_export_manager_v1_interface,
                                        version < 2 ? version : 2);
    }
}

static void registry_global_remove(void *data, struct wl_registry *registry, uint32_t name) {
    (void)data; (void)registry; (void)name;
}

static const struct wl_registry_listener registry_listener = {
    .global = registry_global,
    .global_remove = registry_global_remove,
};

static void frame_buffer(void *data, struct hyprland_toplevel_export_frame_v1 *frame, uint32_t format,
                         uint32_t width, uint32_t height, uint32_t stride) {
    (void)frame;
    struct sc_ctx *ctx = data;
    // Several shm formats may be offered; take the first 32-bit one.
    if (ctx->have_buffer) return;
    ctx->have_buffer = 1;
    ctx->want_format = format;
    ctx->want_width = width;
    ctx->want_height = height;
    ctx->want_stride = stride;
}

static void frame_damage(void *d, struct hyprland_toplevel_export_frame_v1 *f, uint32_t x, uint32_t y,
                         uint32_t w, uint32_t h) {
    (void)d; (void)f; (void)x; (void)y; (void)w; (void)h;
}

static void frame_flags(void *data, struct hyprland_toplevel_export_frame_v1 *f, uint32_t flags) {
    (void)f;
    ((struct sc_ctx *)data)->flags = flags;
}

static void frame_ready(void *data, struct hyprland_toplevel_export_frame_v1 *f, uint32_t a, uint32_t b,
                        uint32_t c) {
    (void)f; (void)a; (void)b; (void)c;
    ((struct sc_ctx *)data)->ready = 1;
}

static void frame_failed(void *data, struct hyprland_toplevel_export_frame_v1 *f) {
    (void)f;
    ((struct sc_ctx *)data)->failed = 1;
}

static void frame_dmabuf(void *d, struct hyprland_toplevel_export_frame_v1 *f, uint32_t fmt, uint32_t w,
                         uint32_t h) {
    (void)d; (void)f; (void)fmt; (void)w; (void)h;
}

static void frame_buffer_done(void *data, struct hyprland_toplevel_export_frame_v1 *f) {
    (void)f;
    ((struct sc_ctx *)data)->buffer_done = 1;
}

static const struct hyprland_toplevel_export_frame_v1_listener frame_listener = {
    .buffer = frame_buffer,
    .damage = frame_damage,
    .flags = frame_flags,
    .ready = frame_ready,
    .failed = frame_failed,
    .linux_dmabuf = frame_dmabuf,
    .buffer_done = frame_buffer_done,
};

static void release_buffer(struct sc_ctx *ctx) {
    if (ctx->buffer) wl_buffer_destroy(ctx->buffer);
    if (ctx->data) munmap(ctx->data, ctx->size);
    ctx->buffer = NULL;
    ctx->data = NULL;
    ctx->size = 0;
}

static int ensure_buffer(struct sc_ctx *ctx) {
    if (ctx->buffer && ctx->width == (int)ctx->want_width && ctx->height == (int)ctx->want_height &&
        ctx->stride == (int)ctx->want_stride && ctx->format == ctx->want_format)
        return 1;
    release_buffer(ctx);
    size_t size = (size_t)ctx->want_stride * ctx->want_height;
    if (size == 0) return 0;
    int fd = memfd_create("slugcapture", MFD_CLOEXEC);
    if (fd < 0) return 0;
    if (ftruncate(fd, (off_t)size) < 0) { close(fd); return 0; }
    void *data = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    if (data == MAP_FAILED) { close(fd); return 0; }
    struct wl_shm_pool *pool = wl_shm_create_pool(ctx->shm, fd, (int32_t)size);
    ctx->buffer = wl_shm_pool_create_buffer(pool, 0, (int32_t)ctx->want_width, (int32_t)ctx->want_height,
                                            (int32_t)ctx->want_stride, ctx->want_format);
    wl_shm_pool_destroy(pool);
    close(fd);
    ctx->data = data;
    ctx->size = size;
    ctx->width = (int)ctx->want_width;
    ctx->height = (int)ctx->want_height;
    ctx->stride = (int)ctx->want_stride;
    ctx->format = ctx->want_format;
    return 1;
}

static long now_ms(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return ts.tv_sec * 1000L + ts.tv_nsec / 1000000L;
}

// Dispatch until *flag (or *flag2) is set or the deadline passes. Returns -1 on connection error.
static int wait_for(struct sc_ctx *ctx, int *flag, int *flag2, long deadline) {
    while (!*flag && !(flag2 && *flag2)) {
        if (wl_display_dispatch_pending(ctx->display) < 0) return -1;
        if (*flag || (flag2 && *flag2)) break;
        if (wl_display_flush(ctx->display) < 0 && errno != EAGAIN) return -1;
        long left = deadline - now_ms();
        if (left <= 0) return 0;
        if (wl_display_prepare_read(ctx->display) != 0) continue;
        struct pollfd pfd = { .fd = wl_display_get_fd(ctx->display), .events = POLLIN };
        int r = poll(&pfd, 1, (int)left);
        if (r <= 0) {
            wl_display_cancel_read(ctx->display);
            if (r < 0 && errno != EINTR) return -1;
            continue;
        }
        if (wl_display_read_events(ctx->display) < 0) return -1;
    }
    return 1;
}

struct sc_ctx *sc_open(void) {
    struct sc_ctx *ctx = calloc(1, sizeof *ctx);
    if (!ctx) return NULL;
    ctx->display = wl_display_connect(NULL);
    if (!ctx->display) { free(ctx); return NULL; }
    ctx->registry = wl_display_get_registry(ctx->display);
    wl_registry_add_listener(ctx->registry, &registry_listener, ctx);
    wl_display_roundtrip(ctx->display);
    if (!ctx->shm || !ctx->manager) {
        if (ctx->manager) hyprland_toplevel_export_manager_v1_destroy(ctx->manager);
        if (ctx->shm) wl_shm_destroy(ctx->shm);
        wl_registry_destroy(ctx->registry);
        wl_display_disconnect(ctx->display);
        free(ctx);
        return NULL;
    }
    return ctx;
}

void sc_close(struct sc_ctx *ctx) {
    if (!ctx) return;
    release_buffer(ctx);
    hyprland_toplevel_export_manager_v1_destroy(ctx->manager);
    wl_shm_destroy(ctx->shm);
    wl_registry_destroy(ctx->registry);
    wl_display_disconnect(ctx->display);
    free(ctx);
}

// Captures the window whose Hyprland address has these low 32 bits. On success returns 1
// and points *data at the pixels (valid until the next call); format is a wl_shm format and
// flags bit 1 means the image is upside down. Returns 0 when the capture failed or timed out
// (window gone, not mapped, ...) and -1 when the Wayland connection is unusable.
int sc_capture(struct sc_ctx *ctx, uint32_t handle, int timeout_ms, void **data, int *width, int *height,
               int *stride, uint32_t *format, uint32_t *flags) {
    ctx->have_buffer = ctx->buffer_done = ctx->ready = ctx->failed = 0;
    ctx->flags = 0;
    long deadline = now_ms() + timeout_ms;
    struct hyprland_toplevel_export_frame_v1 *frame =
        hyprland_toplevel_export_manager_v1_capture_toplevel(ctx->manager, 0, handle);
    hyprland_toplevel_export_frame_v1_add_listener(frame, &frame_listener, ctx);

    int result = 0;
    int r = wait_for(ctx, &ctx->buffer_done, &ctx->failed, deadline);
    if (r < 0) { result = -1; goto done; }
    // Version 1 managers send no buffer_done; the buffer events arrive right after the request.
    if (!ctx->buffer_done && ctx->have_buffer && !ctx->failed) ctx->buffer_done = 1;
    if (!ctx->buffer_done || ctx->failed || !ctx->have_buffer || !ensure_buffer(ctx)) goto done;

    hyprland_toplevel_export_frame_v1_copy(frame, ctx->buffer, 1);
    r = wait_for(ctx, &ctx->ready, &ctx->failed, deadline);
    if (r < 0) { result = -1; goto done; }
    if (!ctx->ready) goto done;

    *data = ctx->data;
    *width = ctx->width;
    *height = ctx->height;
    *stride = ctx->stride;
    *format = ctx->format;
    *flags = ctx->flags;
    result = 1;
done:
    hyprland_toplevel_export_frame_v1_destroy(frame);
    wl_display_flush(ctx->display);
    return result;
}
