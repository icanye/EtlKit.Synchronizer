# ==============================================================================
# Stage 1: 构建 Vue 3 + TypeScript + Naive UI 前端静态产物 (web/dist)
# ==============================================================================
FROM node:22-alpine AS web-build
WORKDIR /src/web

COPY web/package.json web/package-lock.json ./
RUN npm ci

COPY web/ ./
RUN npm run build

# ==============================================================================
# Stage 2: 还原并发布 .NET 9 后端服务
# ==============================================================================
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS api-build
WORKDIR /src

COPY Directory.Build.props nuget.config EtlKit.Synchronizer.sln ./
COPY src/EtlKit.Synchronizer.Core/EtlKit.Synchronizer.Core.csproj src/EtlKit.Synchronizer.Core/
COPY src/EtlKit.Synchronizer.Engine/EtlKit.Synchronizer.Engine.csproj src/EtlKit.Synchronizer.Engine/
COPY src/EtlKit.Synchronizer.Infrastructure/EtlKit.Synchronizer.Infrastructure.csproj src/EtlKit.Synchronizer.Infrastructure/
COPY src/EtlKit.Synchronizer.Api/EtlKit.Synchronizer.Api.csproj src/EtlKit.Synchronizer.Api/

RUN dotnet restore src/EtlKit.Synchronizer.Api/EtlKit.Synchronizer.Api.csproj

COPY src/ src/
RUN dotnet publish src/EtlKit.Synchronizer.Api/EtlKit.Synchronizer.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

# ==============================================================================
# Stage 3: 前后端合一精简生产运行时镜像 (wwwroot 托管 SPA + .NET 9 API)
# ==============================================================================
FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    TZ=Asia/Shanghai \
    Synchronizer__SqliteConnectionString="Data Source=/app/App_Data/synchronizer.db" \
    Synchronizer__DataProtectionKeysPath="/app/App_Data/keys" \
    Synchronizer__BootstrapConfigPath="/app/App_Data/bootstrap.json"

COPY --from=api-build /app/publish ./
COPY --from=web-build /src/web/dist ./wwwroot

RUN mkdir -p /app/App_Data/keys \
    && chown -R $APP_UID:$APP_UID /app/App_Data

VOLUME ["/app/App_Data"]
EXPOSE 8080

USER $APP_UID

ENTRYPOINT ["dotnet", "EtlKit.Synchronizer.Api.dll"]
