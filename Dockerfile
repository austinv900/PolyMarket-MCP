# syntax=docker/dockerfile:1

# The output is portable IL, so always build on the native platform, even for arm64 images.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props PolymarketMcp.slnx ./
COPY src/PolymarketMcp.Server/PolymarketMcp.Server.csproj src/PolymarketMcp.Server/
COPY tests/PolymarketMcp.Tests/PolymarketMcp.Tests.csproj tests/PolymarketMcp.Tests/
RUN dotnet restore PolymarketMcp.slnx
COPY . .

# `docker build --target test .` runs the tests.
FROM build AS test
RUN dotnet test --solution PolymarketMcp.slnx -c Release --no-restore

FROM build AS publish
ARG VERSION=1.0.0
RUN dotnet publish src/PolymarketMcp.Server/PolymarketMcp.Server.csproj -c Release --no-restore -o /app /p:UseAppHost=false -p:Version=$VERSION

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    MCP_TRANSPORT=http \
    DOTNET_NOLOGO=1
COPY --from=publish /app .
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=3s --start-period=10s \
  CMD ["dotnet", "PolymarketMcp.Server.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "PolymarketMcp.Server.dll"]
