# Microsoft.PowerShell.Native 700.0.2 has a glibc ARM64 binary only.
# Build its native library for musl, without adding tools to the application.
FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /native
RUN test "$(uname -m)" = aarch64 && apk add --no-cache cmake g++ make linux-headers
RUN git init -q && \
    git fetch -q --depth=1 https://github.com/PowerShell/PowerShell-Native.git f24d5494b373de20ec3e3d2fdc7c3fc98af1f9f1 && \
    git checkout -q --detach FETCH_HEAD
RUN cmake -S src/libpsl-native -B out -DCMAKE_SYSTEM_NAME=Linux -DCMAKE_SYSTEM_PROCESSOR=arm64 && \
    cmake --build out --target psl-native --parallel 4

FROM scratch AS native
COPY --from=build /native/src/powershell-unix/libpsl-native.so /
COPY --from=build /native/LICENSE.txt /PowerShell-Native.LICENSE.txt

# Only the fixture scripts require a standalone PowerShell.
FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS tests
RUN dotnet tool install PowerShell --version 7.6.11 --tool-path /tools
COPY --from=native /libpsl-native.so /tools/.store/powershell/7.6.11/powershell/7.6.11/tools/net10.0/any/unix/runtimes/linux-arm64/native/libpsl-native.so
ENV PATH="/tools:$PATH"
RUN pwsh -NoProfile -Command '$PSVersionTable.PSVersion'
