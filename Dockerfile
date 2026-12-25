# syntax=docker/dockerfile:1.7
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY global.json Directory.Build.props ./
COPY src/Inferno.Shared/Inferno.Shared.csproj src/Inferno.Shared/
COPY src/Inferno.Server/Inferno.Server.csproj src/Inferno.Server/
RUN dotnet restore src/Inferno.Server/Inferno.Server.csproj

COPY src/ src/
RUN dotnet publish src/Inferno.Server/Inferno.Server.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

ENV Inferno__DataDirectory=/data \
    DOTNET_RUNNING_IN_CONTAINER=true

COPY --from=build /app/publish ./
RUN mkdir -p /data && chown -R app:app /data /app
USER app

VOLUME ["/data"]
EXPOSE 5443/tcp
EXPOSE 5444/udp
HEALTHCHECK --interval=30s --timeout=6s --start-period=15s --retries=3 \
    CMD dotnet Inferno.Server.dll --healthcheck
ENTRYPOINT ["dotnet", "Inferno.Server.dll"]
