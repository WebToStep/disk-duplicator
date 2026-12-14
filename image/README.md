# Live image recipe (probe T-U01)

Minimal Debian 13 + Xfce live image built with live-build, and a QEMU boot test
in three firmware modes (UEFI + Secure Boot, UEFI, legacy BIOS).

Build (needs Docker; output dir is mounted as /out):

    docker run --rm --cpus=3 --memory=6g --memory-swap=6g --privileged --name dd-s0-tu01-build \
        -v <repo>/image:/image:ro -v <outdir>:/out debian:trixie bash /image/build.sh

Boot test (needs /dev/kvm):

    docker run --rm --cpus=3 --memory=6g --memory-swap=6g --privileged --device /dev/kvm --name dd-s0-tu01-test \
        -v <repo>/image:/image:ro -v <outdir>:/out debian:trixie bash /image/test-boot.sh

On Git Bash for Windows prefix docker commands with `MSYS_NO_PATHCONV=1`.
Results (ISO, sizes.txt, logs, screenshots) are written to <outdir>.
