# Trophy Unlocker (standalone PKG version)
#
# Artifacts:
#   eboot.oelf — **SCE ELF (Orbis ELF)**, used as eboot.bin in the pkg
#   eboot.self — corresponding SELF, used only by the PkgTool.Core pipeline (not here)
#
# Why create-fself is required:
#   ld.lld produces a regular ET_DYN ELF without the SCE segments required by PS4
#   (PT_SCE_RELA 0x61000010 / PT_SCE_PROCPARAM 0x61000001 / .sceversion ...).
#   Changing e_type=0xFE10 manually creates a fake SCE ELF, which fails to start after
#   being installed in a pkg with CE-30045-2 / CE-41839-5 ("Cannot start the application").
#   create-fself correctly converts the ELF to SCE ELF (-out=) and SELF (--eboot=).
#
# Requires the OpenOrbis toolchain: export OO_PS4_TOOLCHAIN=/path/to/PS4Toolchain

TOOLCHAIN ?= $(OO_PS4_TOOLCHAIN)
INTDIR    := build

# Link the official stub directly (as in samples/trophies); do not guess prototypes with dlsym.
# UI: VideoOut renders the screen, Pad reads the controller, FreeType renders text.
LIBS := -lc -lkernel -lSceUserService -lSceSysmodule -lSceNpTrophy \
        -lSceVideoOut -lScePad -lSceFreeType -lSceSystemService

CFLAGS := --target=x86_64-pc-freebsd12-elf -fPIC -funwind-tables -c -Wall \
          -isysroot $(TOOLCHAIN) -isystem $(TOOLCHAIN)/include

LDFLAGS := -m elf_x86_64 -pie --script $(TOOLCHAIN)/link.x --eh-frame-hdr \
           -L$(TOOLCHAIN)/lib $(LIBS) $(TOOLCHAIN)/lib/crt1.o

OBJS := $(patsubst source/%.c,$(INTDIR)/%.o,$(wildcard source/*.c))

UNAME_S := $(shell uname -s)
ifeq ($(UNAME_S),Linux)
	CC := clang
	LD := ld.lld
	CDIR := linux
endif
ifeq ($(UNAME_S),Darwin)
	CC := /usr/local/opt/llvm/bin/clang
	LD := /usr/local/opt/llvm/bin/ld.lld
	CDIR := macos
endif

all: eboot.oelf

$(INTDIR):
	mkdir -p $(INTDIR)

# One command produces both SCE ELF (-out) and SELF (--eboot); both must come from the same source.
eboot.oelf: $(INTDIR) $(OBJS)
	$(LD) $(OBJS) -o $(INTDIR)/unlocker.elf $(LDFLAGS)
	$(TOOLCHAIN)/bin/$(CDIR)/create-fself -in=$(INTDIR)/unlocker.elf \
		-out=eboot.oelf --eboot "eboot.self" --paid 0x3800000000000011

$(INTDIR)/%.o: source/%.c
	$(CC) $(CFLAGS) -o $@ $<

clean:
	rm -rf $(INTDIR) eboot.oelf eboot.self

.PHONY: all clean
