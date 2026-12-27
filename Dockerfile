# Dedicated server for Moon Sweepers. The image contains no game files: they are downloaded with your own Steam account or mounted.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
RUN apt-get update && apt-get install -y --no-install-recommends unzip && rm -rf /var/lib/apt/lists/*
COPY loader/ loader/
RUN mkdir -p /out && unzip -q loader/BepInEx*.zip -d /out && rm /out/BepInEx/core/*.xml && install -D -m 644 loader/BepInEx.cfg /out/BepInEx/config/BepInEx.cfg
COPY VERSION ./
COPY refs/ refs/
COPY src/ src/
RUN dotnet build src/Compat/MoonDedicated.Compat.csproj -c Release -v q -p:GameDir=/out -p:InteropDir=/src/refs -o /tmp/compat \
 && dotnet build src/Mod/MoonDedicated.csproj -c Release -v q -p:GameDir=/out -p:InteropDir=/src/refs -o /tmp/mod \
 && install -D -m 644 /tmp/compat/MoonDedicated.Compat.dll /out/BepInEx/patchers/MoonDedicated.Compat.dll \
 && install -D -m 644 /tmp/mod/MoonDedicated.dll /out/BepInEx/plugins/MoonDedicated/MoonDedicated.dll

FROM debian:trixie-slim
ENV DEBIAN_FRONTEND=noninteractive LANG=C.UTF-8
RUN dpkg --add-architecture i386 \
 && apt-get update && apt-get install -y --no-install-recommends ca-certificates curl \
 && install -d /etc/apt/keyrings \
 && curl -fsSL https://dl.winehq.org/wine-builds/winehq.key -o /etc/apt/keyrings/winehq-archive.key \
 && curl -fsSL https://dl.winehq.org/wine-builds/debian/dists/trixie/winehq-trixie.sources -o /etc/apt/sources.list.d/winehq.sources \
 && apt-get update && apt-get install -y --no-install-recommends \
      winehq-stable tini procps tzdata xvfb fonts-dejavu-core libvulkan1 mesa-vulkan-drivers libgnutls30t64 libfreetype6 \
      libc6:i386 libstdc++6:i386 lib32gcc-s1 \
 && rm -rf /var/lib/apt/lists/*
ARG DXVK=3.2.1
ARG DXVK_SHA256=18798917339c189a6b310f7f72a52fb85bbffc3b2c947b7934b5d271e522405c
RUN cd /tmp \
 && curl -fsSL https://github.com/doitsujin/dxvk/releases/download/v$DXVK/dxvk-$DXVK.tar.gz -o dxvk.tar.gz \
 && echo "$DXVK_SHA256  dxvk.tar.gz" | sha256sum -c - \
 && mkdir -p /opt/dxvk && tar -xzf dxvk.tar.gz -C /opt/dxvk --strip-components=1 dxvk-$DXVK/x64 && rm dxvk.tar.gz \
 && mkdir -p /opt/steamcmd && curl -fsSL https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz | tar -xz -C /opt/steamcmd
# Pterodactyl runs containers read-only with another user id, so everything that changes lives in /home/container.
RUN useradd -m -d /home/container -s /bin/bash container \
 && rm -f /etc/machine-id /var/lib/dbus/machine-id && ln -s /home/container/.machine-id /etc/machine-id
COPY --from=build /out/ /opt/moonserver/
COPY src/Server/server.cfg /opt/moonserver.cfg
COPY LICENSE licenses/ /opt/moonserver/BepInEx/plugins/MoonDedicated/licenses/
COPY VERSION docker/start.sh /opt/
RUN sed -i 's/\r$//' /opt/start.sh /opt/VERSION && chmod 755 /opt/start.sh
LABEL org.opencontainers.image.source=https://github.com/DasEric/moonsweepers-server \
      org.opencontainers.image.description="Dedicated server for Moon Sweepers" \
      org.opencontainers.image.licenses=LicenseRef-MoonDedicated
# Starts as root only to make the data folder writable, then continues as "container" (see start.sh).
ENV USER=container HOME=/home/container
WORKDIR /home/container
VOLUME /home/container
EXPOSE 27420/tcp 27420/udp
STOPSIGNAL SIGTERM
ENTRYPOINT ["/usr/bin/tini", "--", "/opt/start.sh"]
