// slugoverlay: minimal Wayland overlay for the Linux port (issue #1, stage 2).
//
// One wlr-layer-shell surface per output, on the OVERLAY layer, anchored to all edges, no
// exclusive zone, no keyboard focus and (by default) an empty input region, so every click goes
// through to the windows underneath. Pixels come from two wl_shm buffers per output that the C#
// side draws into directly (premultiplied ARGB8888, i.e. Skia BGRA8888 premul on little-endian).
// Fractional scaling uses wp_fractional_scale_v1 + wp_viewporter: buffers are allocated in device
// pixels and the viewport maps them back to the logical surface size.
//
// The C# side drives everything from one thread: so_dispatch() to pump events, so_begin_frame()
// to borrow a free buffer when the compositor asked for a frame, so_end_frame() to commit it.

#define _GNU_SOURCE
#include <errno.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>
#include <wayland-client.h>

#include "cursor-shape-v1-client-protocol.h"
#include "fractional-scale-v1-client-protocol.h"
#include "viewporter-client-protocol.h"
#include "wlr-layer-shell-unstable-v1-client-protocol.h"

#define SO_MAX_OUTPUTS 16
#define SO_EVENT_QUEUE 256

// Pointer events handed to C#. Coordinates are surface-local logical pixels.
enum { SO_EV_ENTER = 1, SO_EV_LEAVE = 2, SO_EV_MOTION = 3, SO_EV_BUTTON = 4 };

struct so_event {
    int32_t type;
    int32_t output;   // output index the pointer is on
    double x, y;
    uint32_t button;  // linux input code (BTN_LEFT = 0x110, BTN_RIGHT = 0x111)
    uint32_t pressed;
};

struct so_buffer {
    struct wl_buffer *buffer;
    void *data;
    size_t size;
    int width, height, stride;
    int busy;
};

struct so_output {
    struct so_ctx *ctx;
    struct wl_output *wl_output;
    uint32_t global_name;
    char name[64];
    int alive;

    struct wl_surface *surface;
    struct zwlr_layer_surface_v1 *layer;
    struct wp_viewport *viewport;
    struct wp_fractional_scale_v1 *fractional;
    int configured;
    int logical_w, logical_h;
    int scale120;     // preferred scale * 120 (120 = 1.0)
    int frame_ready;  // compositor wants a new frame
    struct wl_callback *frame_cb;
    struct so_buffer buffers[2];
    int current;      // buffer handed out by so_begin_frame, -1 if none
};

struct so_ctx {
    struct wl_display *display;
    struct wl_registry *registry;
    struct wl_compositor *compositor;
    struct wl_shm *shm;
    struct zwlr_layer_shell_v1 *layer_shell;
    struct wp_viewporter *viewporter;
    struct wp_fractional_scale_manager_v1 *fractional_manager;
    struct wp_cursor_shape_manager_v1 *cursor_shape_manager;
    struct wl_seat *seat;
    struct wl_pointer *pointer;
    struct wp_cursor_shape_device_v1 *cursor_shape;
    uint32_t enter_serial;
    int pointer_output;  // -1 when the pointer is not over one of our surfaces
    double pointer_x, pointer_y;
    uint32_t cursor_shape_id;
    struct so_event events[SO_EVENT_QUEUE];
    int event_head, event_count;
    struct so_output outputs[SO_MAX_OUTPUTS];
    int output_count;
    int outputs_changed;
    char namespace_[64];
};

// ---- buffers ----

static void buffer_release(void *data, struct wl_buffer *wl_buffer) {
    (void)wl_buffer;
    ((struct so_buffer *)data)->busy = 0;
}

static const struct wl_buffer_listener buffer_listener = { .release = buffer_release };

static void buffer_destroy(struct so_buffer *b) {
    if (b->buffer) wl_buffer_destroy(b->buffer);
    if (b->data) munmap(b->data, b->size);
    memset(b, 0, sizeof(*b));
}

static int buffer_create(struct so_ctx *ctx, struct so_buffer *b, int width, int height) {
    int stride = width * 4;
    size_t size = (size_t)stride * height;
    int fd = memfd_create("slugoverlay", MFD_CLOEXEC);
    if (fd < 0) return -1;
    if (ftruncate(fd, (off_t)size) < 0) { close(fd); return -1; }
    void *data = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    if (data == MAP_FAILED) { close(fd); return -1; }
    memset(data, 0, size);
    struct wl_shm_pool *pool = wl_shm_create_pool(ctx->shm, fd, (int32_t)size);
    b->buffer = wl_shm_pool_create_buffer(pool, 0, width, height, stride, WL_SHM_FORMAT_ARGB8888);
    wl_shm_pool_destroy(pool);
    close(fd);
    wl_buffer_add_listener(b->buffer, &buffer_listener, b);
    b->data = data;
    b->size = size;
    b->width = width;
    b->height = height;
    b->stride = stride;
    b->busy = 0;
    return 0;
}

static void device_size(struct so_output *o, int *w, int *h) {
    // Round like the compositor does for fractional scales.
    *w = (o->logical_w * o->scale120 + 60) / 120;
    *h = (o->logical_h * o->scale120 + 60) / 120;
}

// ---- surface callbacks ----

static void frame_done(void *data, struct wl_callback *cb, uint32_t time) {
    (void)time;
    struct so_output *o = data;
    wl_callback_destroy(cb);
    o->frame_cb = NULL;
    o->frame_ready = 1;
}

static const struct wl_callback_listener frame_listener = { .done = frame_done };

static void layer_configure(void *data, struct zwlr_layer_surface_v1 *layer, uint32_t serial,
                            uint32_t width, uint32_t height) {
    struct so_output *o = data;
    zwlr_layer_surface_v1_ack_configure(layer, serial);
    if ((int)width != o->logical_w || (int)height != o->logical_h) {
        o->logical_w = (int)width;
        o->logical_h = (int)height;
        o->ctx->outputs_changed = 1;
    }
    if (!o->configured) {
        o->configured = 1;
        o->frame_ready = 1;
    }
}

static void layer_closed(void *data, struct zwlr_layer_surface_v1 *layer) {
    (void)layer;
    struct so_output *o = data;
    o->alive = 0;
    o->ctx->outputs_changed = 1;
}

static const struct zwlr_layer_surface_v1_listener layer_listener = {
    .configure = layer_configure,
    .closed = layer_closed,
};

static void preferred_scale(void *data, struct wp_fractional_scale_v1 *f, uint32_t scale) {
    (void)f;
    struct so_output *o = data;
    if ((int)scale != o->scale120) {
        o->scale120 = (int)scale;
        o->ctx->outputs_changed = 1;
        o->frame_ready = 1;
    }
}

static const struct wp_fractional_scale_v1_listener fractional_listener = {
    .preferred_scale = preferred_scale,
};

// ---- wl_output ----

static void output_geometry(void *d, struct wl_output *o, int32_t x, int32_t y, int32_t pw, int32_t ph,
                            int32_t sp, const char *make, const char *model, int32_t transform) {
    (void)d; (void)o; (void)x; (void)y; (void)pw; (void)ph; (void)sp; (void)make; (void)model; (void)transform;
}
static void output_mode(void *d, struct wl_output *o, uint32_t flags, int32_t w, int32_t h, int32_t r) {
    (void)d; (void)o; (void)flags; (void)w; (void)h; (void)r;
}
static void output_done(void *d, struct wl_output *o) { (void)d; (void)o; }
static void output_scale(void *d, struct wl_output *o, int32_t f) {
    struct so_output *out = d;
    (void)o;
    if (!out->fractional) out->scale120 = f * 120;
}
static void output_name(void *d, struct wl_output *o, const char *name) {
    (void)o;
    struct so_output *out = d;
    snprintf(out->name, sizeof(out->name), "%s", name);
    out->ctx->outputs_changed = 1;
}
static void output_description(void *d, struct wl_output *o, const char *desc) { (void)d; (void)o; (void)desc; }

static const struct wl_output_listener output_listener = {
    .geometry = output_geometry,
    .mode = output_mode,
    .done = output_done,
    .scale = output_scale,
    .name = output_name,
    .description = output_description,
};

static void create_layer(struct so_ctx *ctx, struct so_output *o) {
    o->surface = wl_compositor_create_surface(ctx->compositor);
    // Empty input region: the overlay never takes clicks unless so_set_input_rects says so.
    struct wl_region *region = wl_compositor_create_region(ctx->compositor);
    wl_surface_set_input_region(o->surface, region);
    wl_region_destroy(region);
    if (ctx->viewporter) o->viewport = wp_viewporter_get_viewport(ctx->viewporter, o->surface);
    if (ctx->fractional_manager) {
        o->fractional = wp_fractional_scale_manager_v1_get_fractional_scale(ctx->fractional_manager, o->surface);
        wp_fractional_scale_v1_add_listener(o->fractional, &fractional_listener, o);
    }
    o->layer = zwlr_layer_shell_v1_get_layer_surface(ctx->layer_shell, o->surface, o->wl_output,
                                                     ZWLR_LAYER_SHELL_V1_LAYER_OVERLAY, ctx->namespace_);
    zwlr_layer_surface_v1_add_listener(o->layer, &layer_listener, o);
    zwlr_layer_surface_v1_set_anchor(o->layer,
        ZWLR_LAYER_SURFACE_V1_ANCHOR_TOP | ZWLR_LAYER_SURFACE_V1_ANCHOR_BOTTOM |
        ZWLR_LAYER_SURFACE_V1_ANCHOR_LEFT | ZWLR_LAYER_SURFACE_V1_ANCHOR_RIGHT);
    zwlr_layer_surface_v1_set_size(o->layer, 0, 0);
    zwlr_layer_surface_v1_set_exclusive_zone(o->layer, -1);
    zwlr_layer_surface_v1_set_keyboard_interactivity(o->layer, ZWLR_LAYER_SURFACE_V1_KEYBOARD_INTERACTIVITY_NONE);
    wl_surface_commit(o->surface);
}

static void destroy_output(struct so_output *o) {
    for (int i = 0; i < 2; i++) buffer_destroy(&o->buffers[i]);
    if (o->frame_cb) wl_callback_destroy(o->frame_cb);
    if (o->fractional) wp_fractional_scale_v1_destroy(o->fractional);
    if (o->viewport) wp_viewport_destroy(o->viewport);
    if (o->layer) zwlr_layer_surface_v1_destroy(o->layer);
    if (o->surface) wl_surface_destroy(o->surface);
    if (o->wl_output) wl_output_release(o->wl_output);
    struct so_ctx *ctx = o->ctx;
    memset(o, 0, sizeof(*o));
    o->ctx = ctx;
}


// ---- pointer ----

static void push_event(struct so_ctx *ctx, int type, uint32_t button, uint32_t pressed) {
    if (ctx->event_count == SO_EVENT_QUEUE) {  // drop the oldest motion rather than a button
        ctx->event_head = (ctx->event_head + 1) % SO_EVENT_QUEUE;
        ctx->event_count--;
    }
    struct so_event *e = &ctx->events[(ctx->event_head + ctx->event_count) % SO_EVENT_QUEUE];
    e->type = type;
    e->output = ctx->pointer_output;
    e->x = ctx->pointer_x;
    e->y = ctx->pointer_y;
    e->button = button;
    e->pressed = pressed;
    ctx->event_count++;
}

static int output_for_surface(struct so_ctx *ctx, struct wl_surface *surface) {
    for (int i = 0; i < ctx->output_count; i++)
        if (ctx->outputs[i].surface == surface && surface) return i;
    return -1;
}

static void apply_cursor_shape(struct so_ctx *ctx) {
    if (ctx->cursor_shape && ctx->pointer_output >= 0)
        wp_cursor_shape_device_v1_set_shape(ctx->cursor_shape, ctx->enter_serial, ctx->cursor_shape_id);
}

static void pointer_enter(void *data, struct wl_pointer *p, uint32_t serial, struct wl_surface *surface,
                          wl_fixed_t x, wl_fixed_t y) {
    (void)p;
    struct so_ctx *ctx = data;
    ctx->enter_serial = serial;
    ctx->pointer_output = output_for_surface(ctx, surface);
    ctx->pointer_x = wl_fixed_to_double(x);
    ctx->pointer_y = wl_fixed_to_double(y);
    apply_cursor_shape(ctx);  // without this the cursor would be undefined over our surface
    push_event(ctx, SO_EV_ENTER, 0, 0);
}

static void pointer_leave(void *data, struct wl_pointer *p, uint32_t serial, struct wl_surface *surface) {
    (void)p; (void)serial; (void)surface;
    struct so_ctx *ctx = data;
    push_event(ctx, SO_EV_LEAVE, 0, 0);
    ctx->pointer_output = -1;
}

static void pointer_motion(void *data, struct wl_pointer *p, uint32_t time, wl_fixed_t x, wl_fixed_t y) {
    (void)p; (void)time;
    struct so_ctx *ctx = data;
    ctx->pointer_x = wl_fixed_to_double(x);
    ctx->pointer_y = wl_fixed_to_double(y);
    // Coalesce consecutive motions so a fast mouse cannot flood the queue.
    if (ctx->event_count > 0) {
        struct so_event *last = &ctx->events[(ctx->event_head + ctx->event_count - 1) % SO_EVENT_QUEUE];
        if (last->type == SO_EV_MOTION && last->output == ctx->pointer_output) {
            last->x = ctx->pointer_x;
            last->y = ctx->pointer_y;
            return;
        }
    }
    push_event(ctx, SO_EV_MOTION, 0, 0);
}

static void pointer_button(void *data, struct wl_pointer *p, uint32_t serial, uint32_t time,
                           uint32_t button, uint32_t state) {
    (void)p; (void)serial; (void)time;
    push_event(data, SO_EV_BUTTON, button, state == WL_POINTER_BUTTON_STATE_PRESSED);
}

static void pointer_axis(void *d, struct wl_pointer *p, uint32_t t, uint32_t a, wl_fixed_t v) {
    (void)d; (void)p; (void)t; (void)a; (void)v;
}
static void pointer_frame(void *d, struct wl_pointer *p) { (void)d; (void)p; }
static void pointer_axis_source(void *d, struct wl_pointer *p, uint32_t s) { (void)d; (void)p; (void)s; }
static void pointer_axis_stop(void *d, struct wl_pointer *p, uint32_t t, uint32_t a) { (void)d; (void)p; (void)t; (void)a; }
static void pointer_axis_discrete(void *d, struct wl_pointer *p, uint32_t a, int32_t v) { (void)d; (void)p; (void)a; (void)v; }

static const struct wl_pointer_listener pointer_listener = {
    .enter = pointer_enter,
    .leave = pointer_leave,
    .motion = pointer_motion,
    .button = pointer_button,
    .axis = pointer_axis,
    .frame = pointer_frame,
    .axis_source = pointer_axis_source,
    .axis_stop = pointer_axis_stop,
    .axis_discrete = pointer_axis_discrete,
};

static void seat_capabilities(void *data, struct wl_seat *seat, uint32_t caps) {
    struct so_ctx *ctx = data;
    int has_pointer = (caps & WL_SEAT_CAPABILITY_POINTER) != 0;
    if (has_pointer && !ctx->pointer) {
        ctx->pointer = wl_seat_get_pointer(seat);
        wl_pointer_add_listener(ctx->pointer, &pointer_listener, ctx);
        if (ctx->cursor_shape_manager)
            ctx->cursor_shape = wp_cursor_shape_manager_v1_get_pointer(ctx->cursor_shape_manager, ctx->pointer);
    } else if (!has_pointer && ctx->pointer) {
        if (ctx->cursor_shape) wp_cursor_shape_device_v1_destroy(ctx->cursor_shape);
        ctx->cursor_shape = NULL;
        wl_pointer_release(ctx->pointer);
        ctx->pointer = NULL;
        ctx->pointer_output = -1;
    }
}

static void seat_name(void *data, struct wl_seat *seat, const char *name) { (void)data; (void)seat; (void)name; }

static const struct wl_seat_listener seat_listener = {
    .capabilities = seat_capabilities,
    .name = seat_name,
};

// ---- registry ----

static void registry_global(void *data, struct wl_registry *registry, uint32_t name,
                            const char *interface, uint32_t version) {
    struct so_ctx *ctx = data;
    if (strcmp(interface, wl_compositor_interface.name) == 0) {
        ctx->compositor = wl_registry_bind(registry, name, &wl_compositor_interface, 4);
    } else if (strcmp(interface, wl_shm_interface.name) == 0) {
        ctx->shm = wl_registry_bind(registry, name, &wl_shm_interface, 1);
    } else if (strcmp(interface, zwlr_layer_shell_v1_interface.name) == 0) {
        ctx->layer_shell = wl_registry_bind(registry, name, &zwlr_layer_shell_v1_interface, version < 4 ? version : 4);
    } else if (strcmp(interface, wp_viewporter_interface.name) == 0) {
        ctx->viewporter = wl_registry_bind(registry, name, &wp_viewporter_interface, 1);
    } else if (strcmp(interface, wp_fractional_scale_manager_v1_interface.name) == 0) {
        ctx->fractional_manager = wl_registry_bind(registry, name, &wp_fractional_scale_manager_v1_interface, 1);
    } else if (strcmp(interface, wp_cursor_shape_manager_v1_interface.name) == 0) {
        ctx->cursor_shape_manager = wl_registry_bind(registry, name, &wp_cursor_shape_manager_v1_interface, 1);
    } else if (strcmp(interface, wl_seat_interface.name) == 0 && !ctx->seat) {
        ctx->seat = wl_registry_bind(registry, name, &wl_seat_interface, version < 5 ? version : 5);
        wl_seat_add_listener(ctx->seat, &seat_listener, ctx);
    } else if (strcmp(interface, wl_output_interface.name) == 0 && version >= 4) {
        for (int i = 0; i < SO_MAX_OUTPUTS; i++) {
            struct so_output *o = &ctx->outputs[i];
            if (o->wl_output) continue;
            o->ctx = ctx;
            o->global_name = name;
            o->alive = 1;
            o->scale120 = 120;
            o->current = -1;
            o->wl_output = wl_registry_bind(registry, name, &wl_output_interface, 4);
            wl_output_add_listener(o->wl_output, &output_listener, o);
            if (i >= ctx->output_count) ctx->output_count = i + 1;
            if (ctx->layer_shell && ctx->compositor) create_layer(ctx, o);
            ctx->outputs_changed = 1;
            break;
        }
    }
}

static void registry_global_remove(void *data, struct wl_registry *registry, uint32_t name) {
    (void)registry;
    struct so_ctx *ctx = data;
    for (int i = 0; i < ctx->output_count; i++) {
        if (ctx->outputs[i].wl_output && ctx->outputs[i].global_name == name) {
            destroy_output(&ctx->outputs[i]);
            ctx->outputs_changed = 1;
        }
    }
}

static const struct wl_registry_listener registry_listener = {
    .global = registry_global,
    .global_remove = registry_global_remove,
};

// ---- exported API ----

struct so_ctx *so_open(const char *namespace_) {
    struct so_ctx *ctx = calloc(1, sizeof(*ctx));
    if (!ctx) return NULL;
    snprintf(ctx->namespace_, sizeof(ctx->namespace_), "%s", namespace_ ? namespace_ : "slugcat");
    ctx->pointer_output = -1;
    ctx->cursor_shape_id = WP_CURSOR_SHAPE_DEVICE_V1_SHAPE_DEFAULT;
    ctx->display = wl_display_connect(NULL);
    if (!ctx->display) { free(ctx); return NULL; }
    ctx->registry = wl_display_get_registry(ctx->display);
    wl_registry_add_listener(ctx->registry, &registry_listener, ctx);
    wl_display_roundtrip(ctx->display);
    if (!ctx->compositor || !ctx->shm || !ctx->layer_shell) {
        fprintf(stderr, "slugoverlay: compositor lacks wl_compositor/wl_shm/zwlr_layer_shell_v1\n");
        wl_display_disconnect(ctx->display);
        free(ctx);
        return NULL;
    }
    // Outputs announced before the layer shell was bound still need their surfaces.
    for (int i = 0; i < ctx->output_count; i++)
        if (ctx->outputs[i].wl_output && !ctx->outputs[i].surface) create_layer(ctx, &ctx->outputs[i]);
    wl_display_roundtrip(ctx->display);
    wl_display_roundtrip(ctx->display);
    return ctx;
}

void so_close(struct so_ctx *ctx) {
    if (!ctx) return;
    for (int i = 0; i < ctx->output_count; i++)
        if (ctx->outputs[i].wl_output) destroy_output(&ctx->outputs[i]);
    if (ctx->cursor_shape) wp_cursor_shape_device_v1_destroy(ctx->cursor_shape);
    if (ctx->pointer) wl_pointer_release(ctx->pointer);
    if (ctx->seat) wl_seat_release(ctx->seat);
    if (ctx->cursor_shape_manager) wp_cursor_shape_manager_v1_destroy(ctx->cursor_shape_manager);
    if (ctx->fractional_manager) wp_fractional_scale_manager_v1_destroy(ctx->fractional_manager);
    if (ctx->viewporter) wp_viewporter_destroy(ctx->viewporter);
    if (ctx->layer_shell) zwlr_layer_shell_v1_destroy(ctx->layer_shell);
    if (ctx->shm) wl_shm_destroy(ctx->shm);
    if (ctx->compositor) wl_compositor_destroy(ctx->compositor);
    wl_registry_destroy(ctx->registry);
    wl_display_disconnect(ctx->display);
    free(ctx);
}

// Pump Wayland events, waiting up to timeout_ms for some to arrive. Returns -1 when the
// connection is gone, otherwise 1 if the output set/sizes changed since the last call, else 0.
int so_dispatch(struct so_ctx *ctx, int timeout_ms) {
    struct wl_display *d = ctx->display;
    while (wl_display_prepare_read(d) != 0) {
        if (wl_display_dispatch_pending(d) < 0) return -1;
    }
    if (wl_display_flush(d) < 0 && errno != EAGAIN) { wl_display_cancel_read(d); return -1; }
    struct pollfd pfd = { .fd = wl_display_get_fd(d), .events = POLLIN };
    int r = poll(&pfd, 1, timeout_ms);
    if (r > 0) {
        if (wl_display_read_events(d) < 0) return -1;
    } else {
        wl_display_cancel_read(d);
        if (r < 0 && errno != EINTR) return -1;
    }
    if (wl_display_dispatch_pending(d) < 0) return -1;
    int changed = ctx->outputs_changed;
    ctx->outputs_changed = 0;
    return changed;
}

int so_output_count(struct so_ctx *ctx) { return ctx->output_count; }

// Fills the output's name (wl_output name, e.g. "eDP-1"), logical size and scale*120.
// Returns 1 when the output exists and its surface is configured, else 0.
int so_output_info(struct so_ctx *ctx, int index, char *name, int name_len,
                   int *logical_w, int *logical_h, int *scale120) {
    if (index < 0 || index >= ctx->output_count) return 0;
    struct so_output *o = &ctx->outputs[index];
    if (!o->wl_output || !o->alive || !o->configured || o->logical_w <= 0) return 0;
    snprintf(name, (size_t)name_len, "%s", o->name);
    *logical_w = o->logical_w;
    *logical_h = o->logical_h;
    *scale120 = o->scale120;
    return 1;
}

// Borrow a buffer to draw the next frame of this output into. Returns 1 and fills the pointer,
// stride and device-pixel size when the compositor wants a frame and a buffer is free; returns 2
// instead of 1 when that buffer was (re)created and therefore holds no previous content.
// Returns 0 when this output should not draw right now.
int so_begin_frame(struct so_ctx *ctx, int index, void **data, int *stride, int *width, int *height) {
    if (index < 0 || index >= ctx->output_count) return 0;
    struct so_output *o = &ctx->outputs[index];
    if (!o->wl_output || !o->alive || !o->configured || !o->frame_ready || o->logical_w <= 0) return 0;
    int w, h;
    device_size(o, &w, &h);
    for (int attempt = 0; attempt < 2; attempt++) {
        int i = (o->current + 1 + attempt) & 1;
        if (o->current < 0) i = attempt;
        struct so_buffer *b = &o->buffers[i];
        if (b->busy) continue;
        int fresh = 0;
        if (!b->buffer || b->width != w || b->height != h) {
            buffer_destroy(b);
            if (buffer_create(ctx, b, w, h) < 0) return 0;
            fresh = 1;
        }
        o->current = i;
        *data = b->data;
        *stride = b->stride;
        *width = b->width;
        *height = b->height;
        return fresh ? 2 : 1;
    }
    return 0;
}

// Commit the buffer from so_begin_frame. The damage rectangle is in buffer (device) pixels;
// pass w or h <= 0 to damage the whole buffer.
void so_end_frame(struct so_ctx *ctx, int index, int dx, int dy, int dw, int dh) {
    struct so_output *o = &ctx->outputs[index];
    struct so_buffer *b = &o->buffers[o->current];
    wl_surface_attach(o->surface, b->buffer, 0, 0);
    if (dw <= 0 || dh <= 0) wl_surface_damage_buffer(o->surface, 0, 0, INT32_MAX, INT32_MAX);
    else wl_surface_damage_buffer(o->surface, dx, dy, dw, dh);
    if (o->viewport) wp_viewport_set_destination(o->viewport, o->logical_w, o->logical_h);
    else wl_surface_set_buffer_scale(o->surface, o->scale120 / 120 > 0 ? o->scale120 / 120 : 1);
    o->frame_cb = wl_surface_frame(o->surface);
    wl_callback_add_listener(o->frame_cb, &frame_listener, o);
    o->frame_ready = 0;
    b->busy = 1;
    wl_surface_commit(o->surface);
    wl_display_flush(ctx->display);
}

// Replace the input region with these logical-pixel rectangles (x, y, w, h quadruples) and commit.
// count == 0 makes the whole overlay click-through again. Call only when the region changes.
void so_set_input_rects(struct so_ctx *ctx, int index, const int *rects, int count) {
    if (index < 0 || index >= ctx->output_count) return;
    struct so_output *o = &ctx->outputs[index];
    if (!o->surface) return;
    struct wl_region *region = wl_compositor_create_region(ctx->compositor);
    for (int i = 0; i < count; i++)
        wl_region_add(region, rects[i * 4], rects[i * 4 + 1], rects[i * 4 + 2], rects[i * 4 + 3]);
    wl_surface_set_input_region(o->surface, region);
    wl_region_destroy(region);
    // The region is double-buffered state: commit so it applies even when no frame is drawn.
    if (o->configured) {
        wl_surface_commit(o->surface);
        wl_display_flush(ctx->display);
    }
}

// Pop the oldest pointer event. Returns 1 and fills the fields, or 0 when the queue is empty.
int so_next_event(struct so_ctx *ctx, int *type, int *output, double *x, double *y,
                  unsigned *button, int *pressed) {
    if (ctx->event_count == 0) return 0;
    struct so_event *e = &ctx->events[ctx->event_head];
    ctx->event_head = (ctx->event_head + 1) % SO_EVENT_QUEUE;
    ctx->event_count--;
    *type = e->type;
    *output = e->output;
    *x = e->x;
    *y = e->y;
    *button = e->button;
    *pressed = (int)e->pressed;
    return 1;
}

// Cursor shown while the pointer is over the overlay (wp_cursor_shape_device_v1 shape enum:
// 1 default, 4 pointer, 16 grab, 17 grabbing).
void so_set_cursor(struct so_ctx *ctx, unsigned shape) {
    if (ctx->cursor_shape_id == shape) return;
    ctx->cursor_shape_id = shape;
    apply_cursor_shape(ctx);
    wl_display_flush(ctx->display);
}
