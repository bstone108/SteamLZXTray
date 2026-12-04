# Cross-build the native installer (no .NET) with MinGW-w64.
# Usage: make VER=$(tr -d '\n' < ../VERSION.txt)
# CI uses MSVC /MT on windows-latest; this target is for import verification on Linux.

VER ?= 2026.12.04.06
CC  ?= x86_64-w64-mingw32-gcc
WINDRES ?= x86_64-w64-mingw32-windres
OBJDUMP ?= x86_64-w64-mingw32-objdump

VER_MAJOR := $(word 1,$(subst ., ,$(VER)))
VER_MINOR := $(word 2,$(subst ., ,$(VER)))
VER_BUILD := $(word 3,$(subst ., ,$(VER)))
VER_REV   := $(word 4,$(subst ., ,$(VER)))
FILE_MINOR := $(shell printf '%d' $(VER_MINOR))
FILE_BUILD := $(shell printf '%d' $(VER_BUILD))
FILE_REV   := $(shell printf '%d' $(VER_REV))

# Small and self-contained: size optimize, drop unused sections, no ident.
CFLAGS = -Os -municode -mwindows -Wall -Wextra -fno-ident -ffunction-sections -fdata-sections
LDFLAGS = -s -Wl,--gc-sections,--strip-all
CPPFLAGS = -DVER_STR=\"$(VER)\" -DVER_MAJOR=$(VER_MAJOR) -DVER_MINOR=$(FILE_MINOR) -DVER_BUILD=$(FILE_BUILD) -DVER_REV=$(FILE_REV)
LIBS = -lwinhttp -lbcrypt -lversion -ladvapi32 -luser32

OUT ?= SteamLZXTray.exe

.PHONY: all clean verify-imports names test

all: names $(OUT) verify-imports

names:
	python3 ../scripts/gen-asset-names.py

bootstrap.res: bootstrap.rc bootstrap.manifest ../src/app.ico ../src/asset-names.h
	$(WINDRES) $(CPPFLAGS) -O coff -o $@ bootstrap.rc

$(OUT): bootstrap.c release_logic.c release_logic.h bootstrap.res ../src/asset-names.h
	$(CC) $(CFLAGS) $(CPPFLAGS) $(LDFLAGS) -o $@ bootstrap.c release_logic.c bootstrap.res $(LIBS)

# Release-feed logic tests (plain C; runs on the build machine).
test: names
	cc -std=c99 -Wall -Wextra -O1 -o release_logic_tests tests/release_logic_tests.c release_logic.c && ./release_logic_tests

verify-imports: $(OUT)
	@echo "=== Imported DLLs ==="
	@$(OBJDUMP) -p $(OUT) | awk '/DLL Name:/ { print }'
	@echo "=== size ==="
	@wc -c $(OUT)
	@if $(OBJDUMP) -p $(OUT) | grep -Ei 'DLL Name:.*(hostfxr|coreclr|hostpolicy|mscoree|vcruntime|msvcp)' ; then \
		echo "FAIL: installer imports a .NET or VC-redist library" >&2; exit 1; \
	fi
	@echo "OK: no hostfxr/coreclr/hostpolicy/mscoree/vcruntime/msvcp imports"

clean:
	rm -f $(OUT) bootstrap.res release_logic_tests
