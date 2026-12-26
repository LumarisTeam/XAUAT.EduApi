FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
# 日志库 logs/logs.db 的目录必须预先建好并交给运行用户：compose 把命名卷挂到 /app/logs，
# 镜像里没有这个目录时 Docker 会以 root 创建它，非 root 进程写不进去。
# /app/user-keys 同理，存放用户密钥专用的密钥环（USER_KEYS_DATA_PROTECTION_PATH），只允许运行用户访问。
RUN mkdir -p /app/logs /app/user-keys && chown $APP_UID /app/logs /app/user-keys && chmod 700 /app/user-keys
USER $APP_UID
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["XAUAT.EduApi/XAUAT.EduApi.csproj", "XAUAT.EduApi/"]
RUN dotnet restore "XAUAT.EduApi/XAUAT.EduApi.csproj"
COPY . .
WORKDIR "/src/XAUAT.EduApi"
RUN dotnet build "XAUAT.EduApi.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "XAUAT.EduApi.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "XAUAT.EduApi.dll"]
