# Builds libslugoverlay.so (Wayland layer-shell overlay helper). Needs wayland-client + wayland-scanner.
OUT ?= build
PROTOCOLS = wlr-layer-shell-unstable-v1 fractional-scale-v1 viewporter xdg-shell cursor-shape-v1 tablet-v2 hyprland-toplevel-export-v1 wlr-foreign-toplevel-management-unstable-v1
HEADERS = $(PROTOCOLS:%=$(OUT)/%-client-protocol.h)
SOURCES = $(PROTOCOLS:%=$(OUT)/%-protocol.c)
CFLAGS ?= -O2 -g
CFLAGS += -Wall -Wextra -fPIC -std=c11 -I$(OUT) $(shell pkg-config --cflags wayland-client)
LDLIBS = $(shell pkg-config --libs wayland-client)

$(OUT)/libslugoverlay.so: slugoverlay.c wincapture.c $(HEADERS) $(SOURCES)
	$(CC) $(CFLAGS) -shared -o $@ slugoverlay.c wincapture.c $(SOURCES) $(LDLIBS)

$(OUT)/%-client-protocol.h: protocols/%.xml | $(OUT)
	wayland-scanner client-header $< $@

$(OUT)/%-protocol.c: protocols/%.xml | $(OUT)
	wayland-scanner private-code $< $@

$(OUT):
	mkdir -p $@

clean:
	rm -rf $(OUT)

.PHONY: clean
