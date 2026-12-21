#!/usr/bin/env bash

set -e
# PACKAGER_SCRIPT and PACKAGER_DIR must be set before sourcing common.functions
PACKAGER_SCRIPT=$(readlink -f $0)
PACKAGER_DIR=$(dirname $PACKAGER_SCRIPT)

source $PACKAGER_DIR/../common/common.functions

[ $VALIDATED -ne 1 ] && exit 1

mkdir -p $DEST_DIR

# Builds a package from its staging directory with its own copyright file or the shared one
build_deb() {
	local name=$(basename $1)
	name=${name%%_*}
	local copyright=$PACKAGER_DIR/copyright/$name
	[ -f $copyright ] || copyright=$PACKAGER_DIR/copyright/default
	install -D -m 644 $copyright $1/usr/share/doc/$name/copyright
	dpkg-deb --build -Zxz $1 $DEST_DIR
}

pkg_progs() {
	echo "- Packaging programs..."

	if [ $AOT -eq 1 ] ; then
		sed -i -E "s/, *duetruntime \([^)]*\)//;s/duetruntime \([^)]*\), *//" \
			$DEST_DIR/duetcontrolserver_$dsfver/DEBIAN/control \
			$DEST_DIR/duettools_$dsfver/DEBIAN/control \
			$DEST_DIR/duetwebserver_$dsfver/DEBIAN/control
	fi

	sed -i "s/TARGET_ARCH/$TARGET_ARCH/g" $DEST_DIR/duetcontrolserver_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetcontrolserver_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetcontrolserver_$dsfver/DEBIAN/changelog
	build_deb $DEST_DIR/duetcontrolserver_$dsfver

	sed -i "s/TARGET_ARCH/$TARGET_ARCH/g" $DEST_DIR/duetwebserver_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetwebserver_$dsfver/DEBIAN/control
	build_deb $DEST_DIR/duetwebserver_$dsfver

	sed -i "s/TARGET_ARCH/$TARGET_ARCH/g" $DEST_DIR/duetpluginservice_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetpluginservice_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetpluginservice_$dsfver/DEBIAN/changelog
	build_deb $DEST_DIR/duetpluginservice_$dsfver

	sed -i "s/TARGET_ARCH/$TARGET_ARCH/g" $DEST_DIR/duettools_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duettools_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duettools_$dsfver/DEBIAN/changelog
	build_deb $DEST_DIR/duettools_$dsfver

	if [ $AOT -eq 0 ] ; then
		sed -i "s/TARGET_ARCH/$TARGET_ARCH/g" $DEST_DIR/duetruntime_$dsfver/DEBIAN/control
		sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetruntime_$dsfver/DEBIAN/control
		sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetruntime_$dsfver/DEBIAN/changelog
		build_deb $DEST_DIR/duetruntime_$dsfver
	fi
}

pkg_plugins() {
	echo "- Packaging plugins..."

	sed -i "s/TARGET_ARCH/$TARGET_ARCH/g" $DEST_DIR/duetpimanagementplugin_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetpimanagementplugin_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetpimanagementplugin_$dsfver/DEBIAN/changelog
	build_deb $DEST_DIR/duetpimanagementplugin_$dsfver
}

pkg_sd() {
	echo "- Packaging virtual SD card package v$sdver..."

	sed -i "s/TARGET_ARCH/$TARGET_ARCH/g" $DEST_DIR/duetsd_$sdver/DEBIAN/control
	sed -i "s/SDVER/$sdver/g" $DEST_DIR/duetsd_$sdver/DEBIAN/control
	build_deb $DEST_DIR/duetsd_$sdver
}

pkg_dwc() {
	echo "- Packaging DWC..."

	sed -i "s/TARGET_ARCH/$TARGET_ARCH/g" $DEST_DIR/duetwebcontrol_$dwcver/DEBIAN/control
	sed -i "s/DWCVER/$(echo $dwcver | sed -e 's/-/~/g')/g" $DEST_DIR/duetwebcontrol_$dwcver/DEBIAN/control
	build_deb $DEST_DIR/duetwebcontrol_$dwcver
}

pkg_meta() {
	echo "- Packaging meta..."

	# Without a DWC build in the same run, depend on the duetwebcontrol package already in the destination
	if [ -z "$dwcver" ] ; then
		dwcver=$(dpkg-deb --field $DEST_DIR/binary-$TARGET_ARCH/duetwebcontrol_*.deb Version 2>/dev/null || :)
		[ -z "$dwcver" ] && { echo "No DWC version: build dwc too or put its package into $DEST_DIR/binary-$TARGET_ARCH" ; exit 1 ; }
	fi

	sed -i "s/TARGET_ARCH/$TARGET_ARCH/g" $DEST_DIR/duetsoftwareframework_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetsoftwareframework_$dsfver/DEBIAN/control
	sed -i "s/SDVER/$(echo $sdver | sed -e 's/-/~/g')/g" $DEST_DIR/duetsoftwareframework_$dsfver/DEBIAN/control
	sed -i "s/DWCVER/$(echo $dwcver | sed -e 's/-/~/g')/g" $DEST_DIR/duetsoftwareframework_$dsfver/DEBIAN/control
	sed -i "s/DSFVER/$(echo $dsfver | sed -e 's/-/~/g')/g" $DEST_DIR/duetsoftwareframework_$dsfver/DEBIAN/changelog
	build_deb $DEST_DIR/duetsoftwareframework_$dsfver
}

make_package progs
make_package plugins
make_package sd
make_package dwc
make_package meta

if [ $PKGS -eq 1 ] ; then
	echo "Completing package creation"
	if [ -n "$SIGNING_KEY"  ] ; then
		if which dpkg-sig >/dev/null 2>&1 ; then
			dpkg-sig -k $SIGNING_KEY -s builder $DEST_DIR/*.deb
		elif which debsigs >/dev/null 2>&1 ; then
			debsigs --sign=builder --default-key=$SIGNING_KEY $DEST_DIR/*.deb
		else
			echo "Neither dpkg-sig nor debsigs are installed.  Skipping signing."
		fi
	fi

	mkdir -p $DEST_DIR/binary-$TARGET_ARCH
	mv $DEST_DIR/*.deb $DEST_DIR/binary-$TARGET_ARCH
	echo
	echo "Built $DEST_DIR/binary-$TARGET_ARCH"
	du -sch --time $DEST_DIR/binary-$TARGET_ARCH/*
else
	echo
	echo "Built $DEST_DIR"
	du -sch --time $DEST_DIR/*
fi
if [ $CLEANUP -eq 1 ] ; then
	cleanup_tmp
fi
