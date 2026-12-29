# BUILD
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0.101-alpine3.24 AS build

WORKDIR /src

COPY FiatClient/FiatChamp.csproj .
RUN dotnet restore -r linux-musl-x64

COPY FiatClient/ .
RUN dotnet publish --no-restore -r linux-musl-x64 -c Release --self-contained -o /build

# IMAGE
FROM ghcr.io/home-assistant/base:3.24-2026.11.1

# hadolint ignore=DL3018
RUN apk add --no-cache icu-libs libstdc++

COPY run.sh /run.sh
RUN chmod a+x /run.sh

COPY --from=build /build/ /build/

LABEL org.opencontainers.image.source=https://github.com/TheTechNetwork/FiatChamp

CMD [ "/run.sh" ]
