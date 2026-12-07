# syntax=docker/dockerfile:1
# dvd-packager: VIDEO_TS/ISO -> MKV + .dvdmenu sidecar. Based on the same pinned Jellyfin image as the server,
# so the optional QSV HEVC encode uses exactly the jellyfin-ffmpeg (and Intel drivers) your server runs.
ARG JELLYFIN_IMAGE=jellyfin/jellyfin:12.4.20261026-211555@sha256:fea863d0cd9ec445985d9c75fc6ed64e38a1d2766cf0c250a33d553f4fc1b771
ARG ALPINE_IMAGE=alpine:3.22@sha256:49340b346798875b5592e5d420241f2f9cfba5f47e62ebb1446a1b34734e898f
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0@sha256:cf3f65c82e25016f002204a1940137934f5a368b4fa7084b6b744b08a4832eff

# --- static, sandboxed dvdnav-host (same build as the plugin's)
FROM ${ALPINE_IMAGE} AS host
RUN apk add --no-cache build-base meson ninja pkgconf linux-headers curl xz patch file
COPY native/ /src/native/
RUN /src/native/build.sh /out

# --- ffmpeg-dvd (FFmpeg + dvdvideo demuxer + x264), built against the runtime image's own libc
FROM ${JELLYFIN_IMAGE} AS ffmpeg
RUN apt-get update && apt-get install -y --no-install-recommends build-essential nasm pkg-config meson ninja-build \
      curl ca-certificates xz-utils zlib1g-dev libx264-dev && rm -rf /var/lib/apt/lists/*
COPY native/versions.lock /src/versions.lock
COPY packager/build-ffmpeg-dvd.sh /src/build-ffmpeg-dvd.sh
RUN /src/build-ffmpeg-dvd.sh /src/versions.lock /opt/ffmpeg-dvd

# --- the packager itself, self-contained
FROM ${SDK_IMAGE} AS app
WORKDIR /src
COPY DvdMenus.slnx ./
COPY src/DvdMenus.Format/ src/DvdMenus.Format/
COPY src/DvdMenus.Packager/ src/DvdMenus.Packager/
RUN dotnet publish src/DvdMenus.Packager -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true \
      -p:InvariantGlobalization=true -o /out

FROM ${JELLYFIN_IMAGE}
LABEL org.opencontainers.image.source="https://github.com/codemastervy/jellyfin-dvd-menus" \
      org.opencontainers.image.description="DVD backup -> Jellyfin movie folder with the disc's own menus" \
      org.opencontainers.image.licenses="GPL-2.0-or-later"
COPY --from=host /out/dvdnav-host /usr/local/bin/dvdnav-host
COPY --from=ffmpeg /opt/ffmpeg-dvd/bin/ffmpeg /usr/local/bin/ffmpeg-dvd
COPY --from=ffmpeg /opt/ffmpeg-dvd/bin/ffprobe /usr/local/bin/ffprobe-dvd
COPY --from=app /out/dvd-packager /usr/local/bin/dvd-packager
ENV FFMPEG_DVD=/usr/local/bin/ffmpeg-dvd FFPROBE_DVD=/usr/local/bin/ffprobe-dvd \
    JELLYFIN_FFMPEG=/usr/lib/jellyfin-ffmpeg/ffmpeg DVDNAV_HOST=/usr/local/bin/dvdnav-host DVDPKG_WORK=/work \
    DOTNET_gcServer=0 HOME=/tmp
RUN mkdir -p /work /inbox /movies && chown 1000:3000 /work && \
    /usr/local/bin/dvd-packager --version && /usr/local/bin/dvdnav-host --version && \
    /usr/local/bin/ffmpeg-dvd -hide_banner -demuxers | grep -q dvdvideo
USER 1000:3000
WORKDIR /work
ENTRYPOINT ["/usr/local/bin/dvd-packager"]
CMD ["watch", "/inbox", "--library", "/movies"]
