# Place under GoldHEN_Plugins_Repository/plugin_src/trophy_unlocker/,
# or build in a standalone directory with OO_PS4_TOOLCHAIN and GOLDHEN_SDK environment variables.
#
# Artifact: trophy_unlocker.prx
# Install: copy to /data/GoldHEN/plugins/ on the PS4 and add a line "trophy_unlocker" to plugins.ini.

TOOLCHAIN ?= $(OO_PS4_TOOLCHAIN)
GH_SDK    ?= $(GOLDHEN_SDK)

OUTPUT_PRX := trophy_unlocker
INTDIR     := build
CDIR       := linux

# Do not link NpTrophy statically: the plugin uses sceKernelDlsym to get addresses from the
# game's libSceNpTrophy, avoiding dependence on whether OpenOrbis provides the corresponding stub.
LIBS := -lGoldHEN_Hook -lSceLibcInternal -lSceSysmodule -lScePad -lSceUserService -lkernel

CFLAGS := -D__FINAL__=1 -D__USE_PRINTF__ \
          --target=x86_64-pc-freebsd12-elf -fPIC -funwind-tables -c -Wall \
          -isysroot $(TOOLCHAIN) -isystem $(TOOLCHAIN)/include \
          -I$(GH_SDK)/include -Iinclude

LDFLAGS := -m elf_x86_64 -pie --script $(TOOLCHAIN)/link.x -e _init \
           --eh-frame-hdr -L$(TOOLCHAIN)/lib -L$(GH_SDK) -L$(GH_SDK)/build $(LIBS)

OBJS := $(INTDIR)/main.o $(INTDIR)/trophy_plugin.o $(INTDIR)/plugin_common.o $(INTDIR)/unlock_order.o

all: $(OUTPUT_PRX).prx

$(INTDIR):
	mkdir -p $(INTDIR)

$(INTDIR)/%.o: source/%.c | $(INTDIR)
	clang $(CFLAGS) -o $@ $<

$(OUTPUT_PRX).elf: $(OBJS)
	ld.lld $(GH_SDK)/build/crtprx.o $(OBJS) -o $@ $(LDFLAGS)

$(OUTPUT_PRX).prx: $(OUTPUT_PRX).elf
	$(TOOLCHAIN)/bin/$(CDIR)/create-fself -in=$(OUTPUT_PRX).elf \
	    -out=$(OUTPUT_PRX).oelf --lib=$(OUTPUT_PRX).prx --paid 0x3800000000000011
	@echo "==> $(OUTPUT_PRX).prx  Copy to /data/GoldHEN/plugins/"

clean:
	rm -rf $(INTDIR) $(OUTPUT_PRX).elf $(OUTPUT_PRX).oelf $(OUTPUT_PRX).prx

.PHONY: all clean
