obj-m += hp-wmi.o

KDIR ?= /lib/modules/$(shell uname -r)/build
PWD  := $(shell pwd)

PKGNAME := $(shell grep -oP 'PACKAGE_NAME="\K[^"]+' dkms.conf 2>/dev/null || echo "hp-wmi-battery-charge")
VERSION := $(shell grep -oP 'PACKAGE_VERSION="\K[^"]+' dkms.conf 2>/dev/null || echo "1.0.0")

# Match the target kernel's compiler (Clang vs GCC) even when headers lack .config.
target_llvm = $(shell if test -r "$(KDIR)/.config"; then grep -qs '^CONFIG_CC_IS_CLANG=y$$' "$(KDIR)/.config" && printf 1; else printf %s "$(filter-out 0,$(LLVM))"; fi)

all: modules

modules:
	$(MAKE) LLVM="$(target_llvm)" -C "$(KDIR)" M="$(PWD)" modules

modules_install:
	$(MAKE) LLVM="$(target_llvm)" -C "$(KDIR)" M="$(PWD)" modules_install

install: all modules_install
	depmod -a

install-dkms:
	dkms add .
	dkms build -m $(PKGNAME) -v $(VERSION)
	dkms install -m $(PKGNAME) -v $(VERSION)

uninstall-dkms:
	dkms remove -m $(PKGNAME) -v $(VERSION) --all
	rm -rf /usr/src/$(PKGNAME)-$(VERSION)

clean:
	$(MAKE) -C "$(KDIR)" M="$(PWD)" clean

.PHONY: all modules modules_install install install-dkms uninstall-dkms clean
