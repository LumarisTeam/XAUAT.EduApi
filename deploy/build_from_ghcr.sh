#!/usr/bin/env bash
#
# 服务器单例部署：从镜像仓库拉取预构建镜像，复用本目录的 compose 定义起一个容器。
#
# 为什么是"拉"而不是"构建"：在服务器上从源码构建要拉 SDK 镜像并跑一次完整的
# dotnet publish，慢且吃满 CPU；而 CI（.github/workflows/deploy-production.yml）
# 已经在 ubuntu-latest 上构建并推送了镜像。本脚本只负责拉取与重启。
#
# 与仓库根目录 build.sh 是两条并行路径，别混着用：
#   本脚本     从镜像仓库拉 CI 构建好的不可变镜像，用 compose 起。部署默认走这条。
#   根目录     从源码构建本地镜像并起容器（走 prod.env），供服务器上没有 registry 凭据时应急。
#
# 两条路径的容器名都是 xauat-eduapi，互相不能叠加：根目录脚本起的是 docker run 直接创建的
# 容器，不带 compose 标签，之后再用本脚本会因容器名冲突而失败，需要先
# `docker rm -f xauat-eduapi`（脚本末尾会把这条命令打出来）。
#
# 与 LoginApi / PaymentAPI 的差异：本服务是三个里唯一映射宿主机端口的（对外提供 API），
# 因此下面能直接用 localhost 自检；另两个刻意不映射端口，只能经共享网络访问。
#
# 用法：
#   ./build_from_ghcr.sh
#   ./build_from_ghcr.sh hkccr.ccs.tencentyun.com/lumaris_hk/xauat.eduapi:<commit-sha>   # 指定版本，也是回滚方式
#   APP_PORT=9090 ./build_from_ghcr.sh
#   IMAGE=... NETWORK_NAME=... COMPOSE_PROJECT_NAME=... ./build_from_ghcr.sh
#   USE_GHCR=1 ./build_from_ghcr.sh       # 改从 ghcr.io 拉（国内一般拉不动）
#   TAKE_OVER=1 ./build_from_ghcr.sh     # 同名容器是 docker run 起的时，先删掉它再起
#   sh build_from_ghcr.sh                 # /bin/sh 是 dash 时同样可用（脚本会自己切到 bash）
#
# 同目录必须有：
#   docker-compose.yml 或 docker-compose.production.yml   （两种名字都认）
#   .env                                                   （见仓库根的 .env.example）

# 服务器上最常见的调用方式是 `sh build_from_ghcr.sh`，而 Debian/Ubuntu 的 /bin/sh 是 dash：
# 它既没有 pipefail，也没有 [[ ]] / (( )) / $SECONDS / $BASH_SOURCE，会在下面那行 set
# 直接以 "Illegal option -o pipefail" 退出，连参数校验都轮不到。
# 检测到当前不是 bash 就用 bash 重新执行自己，让 `sh x.sh` 与 `./x.sh` 完全等价。
if [ -z "${BASH_VERSION:-}" ]; then
  exec bash "$0" "$@"
fi

set -euo pipefail

CONTAINER_NAME="xauat-eduapi"
SERVICE_NAME="app"

# 镜像来源。CI 把同一批 tag 双推两份：ghcr 作归档，腾讯云 TCR 供国内服务器拉取
# （ghcr 的镜像层走 pkg-containers.githubusercontent.com，在国内基本拉不动）。
# 默认走 TCR；要用 ghcr 就 USE_GHCR=1，或用 IMAGE 直接给完整镜像名。
if [[ "${USE_GHCR:-0}" == "1" ]]; then
  DEFAULT_IMAGE="ghcr.io/lumaristeam/xauat.eduapi:latest"
else
  DEFAULT_IMAGE="hkccr.ccs.tencentyun.com/lumaris_hk/xauat.eduapi:latest"
fi
IMAGE="${IMAGE:-${1:-$DEFAULT_IMAGE}}"

# 镜像仓库域名直接从镜像名里取：登录、登出都用它，换 registry 时不必再改别处。
REGISTRY_HOST="${IMAGE%%/*}"

NETWORK_NAME="${NETWORK_NAME:-xauat-net}"
APP_PORT="${APP_PORT:-8080}"
READY_TIMEOUT="${READY_TIMEOUT:-60}"

# compose 的 project 名默认取目录名。这里显式固定，否则固定 container_name 会与旧 project 撞名。
COMPOSE_PROJECT_NAME="${COMPOSE_PROJECT_NAME:-xauat-eduapi}"

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

# 显式导出：compose 插值优先级是 shell 环境 > 同目录 .env
export IMAGE NETWORK_NAME APP_PORT COMPOSE_PROJECT_NAME

# ------------------------------------------------------------------ 前置检查

command -v docker >/dev/null 2>&1 || { echo "错误：未找到 docker。" >&2; exit 1; }
docker compose version >/dev/null 2>&1 || { echo "错误：需要 docker compose v2 插件（docker compose，而非旧版 docker-compose）。" >&2; exit 1; }

if [[ ! "$APP_PORT" =~ ^[0-9]+$ ]] || (( APP_PORT < 1 || APP_PORT > 65535 )); then
  echo "错误：APP_PORT 必须是 1 到 65535 之间的端口号，收到：'$APP_PORT'" >&2
  exit 1
fi

COMPOSE_FILE=""
for candidate in docker-compose.yml docker-compose.yaml docker-compose.production.yml; do
  if [[ -f "$candidate" ]]; then COMPOSE_FILE="$candidate"; break; fi
done
if [[ -z "$COMPOSE_FILE" ]]; then
  echo "错误：$SCRIPT_DIR 下找不到 docker-compose.yml 或 docker-compose.production.yml。" >&2
  exit 1
fi

if [[ ! -f .env ]]; then
  cat >&2 <<'ENV_HELP'
错误：未找到 .env。compose 的 env_file 指向它，缺失时 docker compose 会直接失败。

请在当前目录创建 .env，至少包含：
  ASPNETCORE_ENVIRONMENT=Production
  PAYMENT_API_BASE_URL=http://xauat-paymentapi:8080   # 必需，缺失时启动即失败
  SQL=                                                # 留空 = SQLite；生产建议填 PostgreSQL
  REDIS=                                              # 留空 = 不启用 Redis
  SCHOOL_CODE=XAUAT                                   # 本校在 Luminous 学校表中的代码
  LUMINOUS_INTERNAL_TOKEN=                            # 至少 32 个字符，与 Luminous 的 LUMINOUS_SCHOOL_TOKENS 中本校的值相同；缺失时 MCP 用户密钥不可用

用户密钥的密钥环目录 USER_KEYS_DATA_PROTECTION_PATH 已在 compose 里固定为 /app/user-keys，
存放在命名卷 user-key-ring 中，请与数据库分开备份。

完整说明见仓库根目录的 .env.example。注意 .env 不要提交进 git。
ENV_HELP
  exit 1
fi

# 固定 container_name 被既有容器占用时，compose 只抛一句
# "Conflict. The container name ... is already in use"，既不说原因也不说怎么办，
# 所以这里提前把两种情形分开讲清楚：
#   有 compose 标签但 project 不同 —— compose 不会接管别的 project 的容器
#   完全没有 compose 标签          —— 是 `docker run` 起的（仓库根目录 build.sh 那条源码构建路径）
if docker container inspect "$CONTAINER_NAME" >/dev/null 2>&1; then
  owner="$(docker container inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' "$CONTAINER_NAME" 2>/dev/null || true)"
  [[ "$owner" == "<no value>" ]] && owner=""

  if [[ -z "$owner" ]]; then
    if [[ "${TAKE_OVER:-0}" == "1" ]]; then
      echo "==> 移除既有容器 ${CONTAINER_NAME}（docker run 创建，不受 compose 管理）"
      docker rm -f "$CONTAINER_NAME" >/dev/null
    else
      cat >&2 <<TAKEOVER
错误：容器 $CONTAINER_NAME 已存在，但它不带 compose 标签，也就是由 docker run 直接创建的
      ——多半来自仓库根目录 build.sh 那条源码构建路径。

compose 不会接管这种容器，直接 up 就会报：
  Conflict. The container name "/$CONTAINER_NAME" is already in use

删它之前先确认它确实是可停的旧容器：
  docker inspect -f '{{.Config.Image}}' $CONTAINER_NAME
  docker ps --filter name=$CONTAINER_NAME

确认无误后二选一：
  docker rm -f $CONTAINER_NAME     # 然后重跑本脚本
  TAKE_OVER=1 $0                   # 让本脚本替你删掉再起
TAKEOVER
      exit 1
    fi
  elif [[ "$owner" != "$COMPOSE_PROJECT_NAME" ]]; then
    cat >&2 <<CONFLICT
错误：容器 $CONTAINER_NAME 已存在，但属于另一个 compose project「${owner}」。

compose 不会接管别的 project 的容器。二选一：
  docker rm -f $CONTAINER_NAME          # 让本脚本接管
  COMPOSE_PROJECT_NAME=$owner $0   # 沿用那个 project
CONFLICT
    exit 1
  fi
fi

# ------------------------------------------------------------------ 共享网络

# EduApi 靠 xauat-paymentapi 这个名字解析到支付服务（登录已在 EduApi 内实现，
# 不再依赖 xauat-loginapi），两者必须在同一张网络上。
if ! docker network inspect "$NETWORK_NAME" >/dev/null 2>&1; then
  echo "==> 创建共享网络 $NETWORK_NAME"
  docker network create "$NETWORK_NAME" >/dev/null
fi

# ------------------------------------------------------------------ 镜像仓库登录

# 镜像若为私有，需要凭据。优先用传入的 token（用完即登出）；否则沿用本机已有的
# docker 凭据（此前手动 docker login <registry> 过就行）。
if [[ -n "${PULL_TOKEN:-}" ]]; then
  : "${PULL_USERNAME:?设置了 PULL_TOKEN 就必须同时设置 PULL_USERNAME}"
  trap 'docker logout "$REGISTRY_HOST" >/dev/null 2>&1 || true' EXIT
  printf '%s' "$PULL_TOKEN" | docker login "$REGISTRY_HOST" --username "$PULL_USERNAME" --password-stdin
fi

# ------------------------------------------------------------------ 拉取与启动

# 先记下当前在跑的镜像，末尾用它给出准确的回滚命令
previous_image="$(docker container inspect -f '{{.Config.Image}}' "$CONTAINER_NAME" 2>/dev/null || true)"

echo "==> 拉取镜像 $IMAGE"
docker compose -f "$COMPOSE_FILE" pull "$SERVICE_NAME"

echo "==> 启动容器（project=${COMPOSE_PROJECT_NAME}）"
docker compose -f "$COMPOSE_FILE" up -d --no-build --remove-orphans "$SERVICE_NAME"

# ------------------------------------------------------------------ 就绪等待

# 启动即失败的两大原因：.env 里 PAYMENT_API_BASE_URL 缺失（配置校验直接抛），
# 以及 REDIS 填了地址却连不上（abortConnect 默认 true，进程退出而不是降级）。
# 所以不只看容器在不在跑，还要等它真的监听起来。
echo "==> 等待服务就绪（最多 ${READY_TIMEOUT}s）"
deadline=$(( SECONDS + READY_TIMEOUT ))
ready=0
while (( SECONDS < deadline )); do
  running="$(docker container inspect -f '{{.State.Running}}' "$CONTAINER_NAME" 2>/dev/null || echo false)"
  if [[ "$running" != "true" ]]; then
    echo "错误：容器 $CONTAINER_NAME 已退出。日志：" >&2
    docker logs --tail 60 "$CONTAINER_NAME" >&2 || true
    exit 1
  fi

  # 用 bash 字符串匹配而不是管道 grep：pipefail 下 grep -q 提前退出会让 docker logs 吃到 SIGPIPE。
  logs="$(docker logs "$CONTAINER_NAME" 2>&1 || true)"
  if [[ "$logs" == *"Now listening on"* || "$logs" == *"Application started"* ]]; then
    ready=1
    break
  fi
  sleep 1
done

if (( ! ready )); then
  echo "错误：${READY_TIMEOUT}s 内没等到启动完成。最近日志：" >&2
  docker logs --tail 60 "$CONTAINER_NAME" >&2 || true
  exit 1
fi

# ------------------------------------------------------------------ 收尾

# 只清 dangling 镜像（不带 -a，不会动还有 tag 的镜像）。
docker image prune --force >/dev/null

digest="$(docker image inspect --format '{{index .RepoDigests 0}}' "$IMAGE" 2>/dev/null || true)"

echo
echo "==> 部署完成"
echo "    容器 : $CONTAINER_NAME"
echo "    镜像 : $IMAGE"
if [[ -n "$digest" ]]; then echo "    摘要 : $digest"; fi
echo "    网络 : ${NETWORK_NAME}"
echo "    端口 : 宿主机 ${APP_PORT} -> 容器 8080"
echo
# 本镜像是 aspnet:10.0（Debian，带 shell），与 LoginApi/PaymentAPI 的 chiseled 不同，
# 因此 docker exec 可用。下面那条自检是给宿主机用的，容器内有没有 curl 不作保证。
echo "    自检 : curl -fsS http://localhost:${APP_PORT}/openapi/v1.json >/dev/null && echo ok"
echo "           （本服务没有 /health 端点，openapi 是唯一无副作用的探活目标）"
echo "    排障 : docker logs -f $CONTAINER_NAME"
echo "           docker exec -it $CONTAINER_NAME bash"
if [[ -n "$previous_image" && "$previous_image" != "$IMAGE" ]]; then
  echo "    回滚 : $0 $previous_image"
fi
