FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ["WhiteListApi.csproj", "./"]
RUN dotnet restore "WhiteListApi.csproj"
COPY . .
RUN dotnet publish "WhiteListApi.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
ARG APP_VERSION=""
LABEL org.opencontainers.image.version="${APP_VERSION}"
WORKDIR /app
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
ENV TZ=Europe/Warsaw
ENV DOTNET_GCHeapHardLimit=0x20000000

# Instalacja tzdata dla strefy Europe/Warsaw, curl dla healthcheck oraz przygotowanie katalogu danych dla wolumenu
RUN apt-get update && apt-get install -y --no-install-recommends tzdata curl && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data && chown -R "$APP_UID:$APP_UID" /data

COPY --from=build /app/publish .
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD curl -fsS http://127.0.0.1:8080/livez || exit 1
ENTRYPOINT ["dotnet", "WhiteListApi.dll"]
