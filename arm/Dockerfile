# syntax=docker/dockerfile:1
# arm-dvdmenus: ARM with DVDs backed up whole (menus kept) for dvd-packager. Blu-ray, CD and data discs are stock ARM.
# DVD_MENUS=0 at run time gives stock ARM for DVDs too (MakeMKV + HandBrake), same image.
ARG ARM_IMAGE=automaticrippingmachine/automatic-ripping-machine:2.25.0@sha256:a9486606e7129e932c64960e814b9092f4e7e78e3ea3c8bae2067e2f927306ad
ARG ALPINE_IMAGE=alpine:3.22@sha256:49340b346798875b5592e5d420241f2f9cfba5f47e62ebb1446a1b34734e898f

# dvdnav-host (static), used to check that a backup opens in libdvdnav before it is handed over
FROM ${ALPINE_IMAGE} AS host
RUN apk add --no-cache build-base meson ninja pkgconf linux-headers curl xz patch >/dev/null
COPY native/ /src/native/
RUN /src/native/build.sh /out

FROM ${ARM_IMAGE}
RUN apt-get update -qq \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends dvdbackup patch >/dev/null \
 && rm -rf /var/lib/apt/lists/* \
 && dvdbackup --version 2>&1 | head -1
COPY arm/patch/ /opt/arm-dvdmenus/
RUN /opt/arm-dvdmenus/apply.sh /opt/arm
COPY --from=host /out/dvdnav-host /usr/local/bin/dvdnav-host
ENV DVD_MENUS=1
LABEL org.opencontainers.image.source=https://github.com/codemastervy/jellyfin-dvd-menus \
      org.opencontainers.image.description="Automatic Ripping Machine with DVD menus kept (dvdbackup -M) for dvd-packager" \
      org.opencontainers.image.licenses="MIT AND GPL-2.0-or-later"
