# syntax=docker/dockerfile:1
#
# Jellyfin with DVD menus ready to use:
#   - the official Jellyfin image
#   - libdvdnav (the DVD engine the plugin needs)
#   - the DVD Menus plugin, built from this repository
#   - the web client patched to load the DVD Menus script
#
# Build from the repository root:
#   docker build -f docker/Dockerfile -t jellyfin-dvd-menus .
# It is a drop-in replacement for jellyfin/jellyfin: same volumes, ports and options.

ARG JELLYFIN_TAG=12.4

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY server ./server
COPY clients/web ./clients/web
COPY native ./native
RUN mkdir -p /out/runtimes && dotnet publish server/Jellyfin.Plugin.DvdMenus -c Release -o /out --nologo \
 && sed -n 's:.*<AssemblyVersion>\(.*\)</AssemblyVersion>.*:\1:p' \
        server/Jellyfin.Plugin.DvdMenus/Jellyfin.Plugin.DvdMenus.csproj > /out/VERSION \
 && test -s /out/VERSION

FROM jellyfin/jellyfin:${JELLYFIN_TAG}

RUN apt-get update \
 && apt-get install --no-install-recommends --yes libdvdnav4 \
 && rm -rf /var/lib/apt/lists/*

COPY --from=build /out/Jellyfin.Plugin.DvdMenus.dll /out/DvdMenus.Core.dll /out/dvdmenus-convert.dll /opt/dvdmenus/plugin/
# The plugin's own libdvdnav (native/build.sh), when it was built before the image: converted
# (compressed) discs need its stream API, which Debian's older libdvdnav4 lacks in usable form.
RUN mkdir -p /opt/dvdmenus/plugin/runtimes
COPY --from=build /out/runtimes/ /opt/dvdmenus/plugin/runtimes/
COPY --from=build /out/VERSION /opt/dvdmenus/VERSION
COPY --chmod=755 docker/patch-web.sh docker/entrypoint.sh /opt/dvdmenus/

RUN /opt/dvdmenus/patch-web.sh /jellyfin/jellyfin-web

ENTRYPOINT ["/opt/dvdmenus/entrypoint.sh"]
