# Cross-build the native installer (no .NET) with MinGW-w64.
# Usage: make VER=2026.12.03.07
# CI uses MSVC on windows-latest; this target is for import verification on Linux.

VER ?= 2026.12.03.07
CC  ?= x86_64-w64-mingw32-gcc
WINDRES ?= x86_64-w64-mingw32-windres
OBJDUMP ?= x86_64-w64-mingw32-objdump

VER_MAJOR := $(word 1,$(subst ., ,$(VER)))
VER_MINOR := $(word 2,$(subst ., ,$(VER)))
VER_BUILD := $(word 3,$(subst ., ,$(VER)))
VER_REV   := $(word 4,$(subst ., ,$(VER)))
# File version is unpadded (2026.12.03.07 -> 2026,12,3,7).
FILE_MINOR := $(shell printf '%d' $(VER_MINOR))
FILE_BUILD := $(shell printf '%d' $(VER_BUILD))
FILE_REV   := $(shell printf '%d' $(VER_REV))

CFLAGS = -O2 -municode -mwindows -Wall -Wextra -fno-ident
CPPFLAGS = -DVER_STR=\"$(VER)\" -DVER_MAJOR=$(VER_MAJOR) -DVER_MINOR=$(FILE_MINOR) -DVER_BUILD=$(FILE_BUILD) -DVER_REV=$(FILE_REV)
LIBS = -lwinhttp -lbcrypt -lversion -ladvapi32 -luser32 -lshell32 -lshlwapi -lgdi32 -lcomctl32

OUT ?= SteamLZXTray.exe

.PHONY: all clean verify-imports

all: $(OUT) verify-imports

bootstrap.res: bootstrap.rc bootstrap.manifest ../src/app.ico
	$(WINDRES) $(CPPFLAGS) -O coff -o $@ bootstrap.rc

$(OUT): bootstrap.c bootstrap.res
	$(CC) $(CFLAGS) $(CPPFLAGS) -o $@ bootstrap.c bootstrap.res $(LIBS)

verify-imports: $(OUT)
	@echo "=== Imported DLLs ==="
	@$(OBJDUMP) -p $(OUT) | awk '/DLL Name:/ { print }'
	@if $(OBJDUMP) -p $(OUT) | grep -Ei 'DLL Name:.*(hostfxr|coreclr|hostpolicy|mscoree)' ; then \
		echo "FAIL: installer imports a .NET runtime library" >&2; exit 1; \
	fi
	@echo "OK: no hostfxr/coreclr/hostpolicy/mscoree imports"

clean:
	rm -f $(OUT) bootstrap.res
