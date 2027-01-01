# XAUAT EduApi

西安建筑科技大学教务系统 API 接口项目，提供对学校教务系统的数据访问接口。

## 项目简介

这是一个基于 ASP.NET Core 的 Web API 项目，旨在为西安建筑科技大学（XAUAT）的教务系统提供统一的数据访问接口。该项目通过模拟登录和数据抓取，为移动应用和其他客户端提供标准化的 RESTful API 服务。

## 功能特性

本项目提供了以下主要功能模块：

### 教务相关
- **登录认证** - 用户登录验证
- **通用统一身份认证** - 只填目标 URL + 学号密码，自动发现 CAS 并换取 cookie（`POST /v1/login/unified`）
- **课程信息** - 获取学生课程表
- **成绩查询** - 查询各学期考试成绩
- **考试安排** - 获取考试时间安排
- **培养方案** - 查询专业培养计划
- **学业进度** - 查看学业完成情况
- **空教室查询** - 按校区、教学楼、日期、节次、容量、教室类型查询空闲教室（`GET /v1/classroom/filters`、`POST /v1/classroom/free-rooms`）

### 校园服务
- **校车时刻** - 查询校车运行时间表
- **一卡通消费** - 查询校园卡消费记录

### 应用更新
- **版本检测** - 检查移动端应用最新版本

## 技术架构

- 基于 .NET 9.0 构建
- 使用 Entity Framework Core 进行数据持久化
- 支持 SQLite（开发环境）和 PostgreSQL（生产环境）
- 集成 Redis 缓存提高性能
- 支持 Docker 容器化部署
- 使用 CORS 解决跨域问题

## 环境配置

项目启动时会自动使用 `DotNetEnv` 加载根目录下的 `.env` 文件，不再依赖 `appsettings.json`。

```bash
cp .env.example .env
```

| 变量名 | 说明 | 示例 |
|-------|------|-----|
| SQL | 数据库连接字符串（PostgreSQL） | `Host=localhost;Database=xauat_edu` |
| REDIS | Redis 连接字符串 | `localhost:6379` |
| SERVICE_NAME | 服务名称 | `XAUAT.EduApi` |
| ELECTRICITY_SUBSCRIPTION_SCAN_INTERVAL_MINUTES | 电费订阅扫描间隔（分钟） | `15` |
| SMTP_HOST | SMTP 服务器地址 | `smtp.qq.com` |
| TEST_ACCOUNT_ENABLED | 是否启用测试账号 | `false` |
| UNIFIED_AUTH_ALLOWED_HOSTS | 通用统一身份认证允许访问的目标域名（逗号分隔，支持 `*.域` 与 `*`；内置默认 `*.edu.cn` 且只能追加） | `*.example.com` |
| LOG_VIEW_TOKEN | 日志接口访问令牌（设置后启用鉴权；需与 XAUAT.PaymentAPI 同值） | `change-me` |
| LOG_DB_PATH | 日志库（SQLite）路径，留空为 `logs/logs.db` | `/app/logs/logs.db` |
| SCHOOL_CODE | 本校在 Luminous 学校表中的代码，写入用户密钥供 Luminous 找到本服务；留空为 `XAUAT`，格式无效时启动失败。签发过密钥后不要修改 | `XAUAT` |
| LUMINOUS_INTERNAL_TOKEN | 与 Luminous 共用的服务凭据，每个学校单独一份，至少 32 个字符，与 Luminous 数据库中本校的服务凭据相同；缺失或过短时 MCP 用户密钥不可用，启动时会有警告 | `openssl rand -hex 32` 的输出 |
| USER_KEYS_DATA_PROTECTION_PATH | 用户密钥专用的密钥环目录，需持久化并与数据库分开备份；留空则与应用共用密钥环，启动时会有警告。生产 compose 已固定为 `/app/user-keys` | `/app/user-keys` |

## 部署方式

### CI：只构建镜像，不部署

`.github/workflows/deploy-production.yml` 在推送到 `master` 时先跑测试，再把镜像推送到 GHCR
（`ghcr.io/lumaristeam/xauat.eduapi`，tag 为本次 commit SHA 与 `latest`）。
**它不会碰服务器**——部署由人工在服务器上执行，发布时机因此由你决定，CI 也不必持有服务器私钥。

### 服务器部署

本服务是三个服务里唯一映射宿主机端口的一个（对外提供 API），另外两个只经共享网络被调用。

首次部署前，把部署目录所需的三样东西放到服务器上：

```bash
sudo mkdir -p /opt/xauat-eduapi/deploy
sudo chown -R "$USER" /opt/xauat-eduapi
cd /opt/xauat-eduapi/deploy

# 1) compose 定义与部署脚本（从仓库 deploy/ 目录复制）
scp <本机>:XAUAT.EduApi/deploy/docker-compose.production.yml .
scp <本机>:XAUAT.EduApi/deploy/build_from_ghcr.sh .
chmod +x build_from_ghcr.sh

# 2) 环境文件
curl -fsSL <仓库里的 .env.example> -o .env
sed -i 's/^ASPNETCORE_ENVIRONMENT=.*/ASPNETCORE_ENVIRONMENT=Production/' .env
sed -i 's#^PAYMENT_API_BASE_URL=.*#PAYMENT_API_BASE_URL=http://xauat-paymentapi:8080#' .env
chmod 600 .env
```

`LUMINOUS_INTERNAL_TOKEN` 需要另外填写，并用 Luminous 的管理员接口
`PUT /api/v1/admin/schools/<SCHOOL_CODE>/service-token` 写入同一个值。Luminous 通过学校表里本校的 `website` 访问本服务，该地址必须是 https。用户密钥的密钥环存放在命名卷
`user-key-ring`，请与数据库分开备份；丢失后已保存的用户密钥无法解密。

`PAYMENT_API_BASE_URL` 是必需项，缺失时 EduApi 启动即失败。登录没有上游服务——EduApi 自己
做 CAS/UAAP 握手，`REDIS` 就是登录缓存与封禁状态的存放处（留空则退化为无缓存、无限流）。

之后每次发布：

```bash
cd /opt/xauat-eduapi/deploy
./build_from_ghcr.sh                                            # 拉 :latest
./build_from_ghcr.sh hkccr.ccs.tencentyun.com/lumaris_hk/xauat.eduapi:<sha>   # 指定版本，也是回滚方式
APP_PORT=9090 ./build_from_ghcr.sh                              # 改宿主机端口（默认 8080）
```

脚本会幂等创建共享网络 `xauat-net`、拉取镜像、`docker compose up -d`，并等到日志里出现
`Now listening on` 才报成功；末尾会打印自检命令与准确的回滚命令。

### 镜像仓库与凭据

CI 把同一批 tag 推**两份**：ghcr.io 作归档，腾讯云 TCR 供国内服务器拉取。
服务器默认从 TCR 拉——ghcr 的镜像层走 `pkg-containers.githubusercontent.com`，
在国内基本拉不动（命令能通、认证也能过，就是层下不来）。

工作流从两个 GitHub Actions Variable 读取镜像地址：`MIRROR_REGISTRY`（registry 域名）和
`MIRROR_NAMESPACE`（TCR 命名空间）。当前值是 `hkccr.ccs.tencentyun.com` + `lumaris_hk`。
两者都配了才会双推，缺一个就只推 ghcr。

**地域决定域名，这是最容易踩的一脚。** 腾讯云 TCR 个人版按地域分成互不相通的实例，每个实例
有自己的访问域名：中国大陆是 `ccr.ccs.tencentyun.com`，中国香港是 `hkccr.ccs.tencentyun.com`。
命名空间只存在于它被创建的那个地域的实例里，拿国内域名去推香港的命名空间会被 TCR 回
`denied: no permission! are you logined with another ccr account?`——这句提示看着像账号不对，
实际是域名/实例不对。改命名空间时去 TCR 控制台的实例详情页抄「访问域名」，别手推。

TCR 是私有仓库，服务器需要一组凭据：

1. 腾讯云控制台 → 容器镜像服务 TCR → **把地域切到镜像所在的那个**（香港）→ 个人版实例 →
   实例管理 → **初始化密码**（忘了就「更多 → 重置登录密码」）。密码是**按实例**设的，国内实例的
   那组凭据不一定能用在这个实例上。
2. **用户名是当前登录的腾讯云账号 ID**（主账号 UIN，不是子账号、不是邮箱）
3. 部署时传入：

```bash
PULL_TOKEN=<你设的固定密码> PULL_USERNAME=<腾讯云账号ID> ./build_from_ghcr.sh
```

脚本用完会 `docker logout <registry>`；不传这两个变量则沿用本机已有的 docker 凭据
（即此前手动 `docker login hkccr.ccs.tencentyun.com` 过）。

要改用 ghcr 那份就加 `USE_GHCR=1`，凭据换成一张 GitHub classic PAT
（**只勾 `read:packages`**——GitHub Packages 不支持 fine-grained token）：

```bash
USE_GHCR=1 PULL_TOKEN=<classic PAT> PULL_USERNAME=<你的 GitHub 用户名> ./build_from_ghcr.sh
```

### 从源码构建（备选）

服务器上没有 registry 凭据、或就是要跑当前工作区代码时，用仓库根目录的 `build.sh`：
`git pull` → `docker build` → 换掉旧容器，环境文件是 `prod.env`。它与 `deploy/build_from_ghcr.sh`
是两条并行路径，容器名同为 `xauat-eduapi`，互相不能叠加，切换前需 `docker rm -f xauat-eduapi`。

服务器需已安装 Docker Engine 与 Compose v2 插件，且执行用户有运行 Docker 的权限。

### 本地运行

```bash
cp .env.example .env
dotnet run --project XAUAT.EduApi
```

## API 接口文档

项目集成了 Scalar API 文档，启动后可通过 `/scalar/v1` 路径访问详细的接口文档。

### 通用统一身份认证

`POST /v1/login/unified` —— 只要目标系统用 CAS / 金智 UAAP 做统一认证，填一个受保护的地址加学号密码就能换到 cookie：

```bash
curl -X POST http://localhost:5216/v1/login/unified \
  -H 'Content-Type: application/json' \
  -d '{"url":"https://swjw.xauat.edu.cn/student/index","username":"2023xxxx","password":"..."}'
```

服务端会依次：请求该地址 → 顺着 302 **以及页面里的前端跳转线索**找到认证服务器登录页（连 `service` 参数一起）→ 按页面隐藏域与 `pwdEncryptSalt` 组装表单并登录 → 沿原路跳回，把沿途 cookie 一并返回。响应里的 `cookie` 是**落地站点**那一份会话 cookie，可直接用于后续抓取；`cookies` 是整条链路的全量明细（含 CASTGC 票据）。

> 为什么要读页面线索：新版树维/金智教务前台（如 `swjw.xauat.edu.cn/student/index`）不会一路 302 到 CAS，中间会回一个 200 的前端空壳（`/student/login`），真正的 SSO 入口写在页面 JS 的 `ssoLinkList` 里。只跟 302 的实现会停在这一跳，误报"该地址未跳转到统一身份认证登录页"。

几点约定：

- **目标域名白名单**：默认只放行 `*.edu.cn`，用 `UNIFIED_AUTH_ALLOWED_HOSTS` 追加（只能加不能减）。
- **内网地址一律拒绝**：校验发生在建立 TCP 连接之前，合法域名被解析到 `127.0.0.1` / `10.x` / `169.254.169.254` 同样会被拦下。
- **不接缓存**：与 `POST /v1/login` 不同，这个接口每次都真实登录一次（cookie 自然轮换），不写 Redis、不计入封禁体系。
- 失败映射：请求不合法 → 400，用户名密码错 → 401，目标站点不可达 → 502，并发限流 → 429。

<<<<<<< Updated upstream
=======
### WebView 登录

客户端在 WebView 里打开学校统一认证页，由用户自己完成登录（MFA、改密、扫码都在学校页面上完成），
再把教务系统 cookie 交给服务端校验。**仅支持本科生教务系统**，服务端只校验、不保存 cookie、不写 Redis。

```bash
# 1. 拿 WebView 要打开的登录地址
curl http://localhost:5216/v1/login/webview/url
# {"data":{"url":"https://authserver.xauat.edu.cn/authserver/login?service=...","serviceUrl":"https://swjw.xauat.edu.cn/student/sso/login","cookieHost":"swjw.xauat.edu.cn"},"code":0,"message":"ok"}

# 2. 登录成功、WebView 落到 swjw 后，用原生 cookie API 读出该站点的 cookie 并交给服务端校验
curl http://localhost:5216/v1/login/webview/status \
  -H 'xauat: __pstsid__=...; SESSION=...'
# {"data":{"studentId":"2023xxxx"},"code":0,"message":"ok"}
```

`__pstsid__` 大概率是 HttpOnly，`document.cookie` 读不到，必须用原生 cookie API
（Android `CookieManager`、iOS `WKHTTPCookieStore`、Flutter `flutter_inappwebview`、
React Native `@react-native-cookies/cookies`），并按当前落地页 URL 读取以避免 `Path` 不匹配。

> **只能使用 `Path=/student` 的 cookie**：教务会话的 `__pstsid__` / `SESSION` 属于 `/student`
> 路径；根路径或其它系统下的同名 cookie 不是这套教务会话，提交后必然 401。抓取时请以
> `/student/...` 页面（通常是登录后的落地页）发出的 `Cookie` 头为准。

后续业务接口继续带 `xauat` 头；401 表示 cookie 失效，重新打开 WebView 登录即可。

> Flutter App 的完整接入步骤、`flutter_inappwebview` 示例代码与检查清单见
> [docs/feat-webview-login/README.md](docs/feat-webview-login/README.md)。

>>>>>>> Stashed changes
### 日志查询

`GET /Logs?page=1&pageSize=50` 返回本服务日志，按时间倒序分页。可通过 `level`（最低级别）和 `search`（关键词）筛选。日志存放在本地 SQLite（默认 `logs/logs.db`，可用 `LOG_DB_PATH` 修改），重启后仍可查询，保留最近 31 天、最多 50 万条；写入是批量的，约有 1 秒延迟。配置 `LOG_VIEW_TOKEN` 后，请使用 `X-Log-Token` 请求头或 Bearer Token 访问。

追加 `source=payment` 可查询 XAUAT.PaymentAPI 的日志（`GET /Logs?source=payment&level=Warning`）：EduApi 会把请求连同令牌一起转发到 PaymentAPI 的 `GET /logs`，参数与响应形状完全相同。PaymentAPI 的日志只保留在进程内存中（最近 2000 条，重启即清空）；其 `.env` 必须配置与 EduApi 相同的 `LOG_VIEW_TOKEN`，否则转发会返回 401。`source` 缺省或为 `eduapi` 时查询本服务。

## 主要依赖

- ASP.NET Core 9.0
- Entity Framework Core
- PostgreSQL / SQLite
- Redis
- HttpClientFactory
- Scalar API 文档工具

## 注意事项

1. 本项目仅用于学习和技术研究目的
2. 使用时需要遵守学校相关规定，不得用于非法用途
3. 开发者不对因使用本项目造成的任何后果负责

## 许可证

本项目采用 MIT 许可证，详情请查看 [LICENSE](LICENSE) 文件。

### 校园助手部署

助手默认关闭。同机部署时，在现有 deploy/.env 中增加以下配置，替换两个密钥占位符。

```dotenv
ASSISTANT_ENABLED=false
ASSISTANT_UNDERGRADUATE=false
ASSISTANT_ALLOW_INTERNAL_HTTP=true
ASSISTANT_CHAT_URL=http://xauat-data-ai:8080/v1/chat
ASSISTANT_CHAT_KEY=<与 CHAT_SERVICE_KEY 一致>
ASSISTANT_CALLBACK_KEY=<与 CALLBACK_SERVICE_KEY 一致>
```

Go 侧设置 `APP_MODE=live` 和 `ALLOW_INTERNAL_HTTP=true`。Go 内置 `GET http://xauat-eduapi:8080/v1/exam`，无需配置教务基础地址或逐项接口地址。Docker 别名必须解析到签发 Grant 的同一实例。双方部署脚本默认复用或创建 `xauat-net`，自定义 NETWORK_NAME 时需一致。容器通过别名直连 8080，不经过宿主机端口。此模式不需要内部证书。HTTP 不加密授权和考试数据，只适用于可信同机网络。跨主机时关闭两端 HTTP 开关，改用 HTTPS 地址并为 Go 配置 TLS。TLS 模式下 Go 固定访问 `https://xauat-eduapi:8080/v1/exam`，配对端需直接提供 HTTPS，证书须覆盖该主机名且受 Go 容器信任。

助手配置优先读取上面的大写单下划线变量。仅在新变量不存在时兼容旧的双下划线写法。迁移时保留原值并替换变量名，重新创建容器。若回滚到旧镜像，请同时恢复旧变量名。

通过密钥管理为 `ASSISTANT_CHAT_KEY` 和 `ASSISTANT_CALLBACK_KEY` 分别注入不同的随机密钥，对应 Go 的 `CHAT_SERVICE_KEY` 与 `CALLBACK_SERVICE_KEY`。每个副本与 Go 一对一部署。Grant 和教务会话只在发起实例内存中保留，断开、到期或进程重启后不能重用。

升级前关闭 `ASSISTANT_UNDERGRADUATE` 并等待在途请求结束。从 Go 环境中删除旧考试地址配置，先更新 Go，再更新 EduApi。确认两个容器位于同一个 `xauat-net`，先验收百科，再在隔离环境开启本科查询。旧版与新版考试协议不兼容，回滚时关闭本科查询并成对恢复镜像及对应配置。

`GET /v1/exam` 保持现有 Cookie 路径。助手使用回调服务密钥和一次性 Bearer Grant，公共中间件按 `[AssistantRead(UserDataScopes.Exams)]` 校验权限，拒绝查询参数及混用 Cookie。只返回本人实时考试的名称、时间和地点。

网关公开 POST /v1/assistant/chat，禁用缓冲、重试、正文和认证头日志，超时大于 27 秒。公网网关拒绝带 `X-Assistant-Service` 的请求，保留 App 的普通 `GET /v1/exam`。用防火墙限制宿主机映射端口，防止绕过网关。上游代理应保留可信来源 IP，聊天限额为每来源每分钟 20 次、每实例并发 16。设置 ASSISTANT_ENABLED=true 后可匿名查百科。本科两账号交叉验收通过后才允许 ASSISTANT_UNDERGRADUATE=true。研究生系统未接入考试。出现异常先将本科开关关闭，严重时关闭总开关并重启以清理在途授权，同时关闭 Luminous 学校入口。重新验证双方凭据和两账号隔离后恢复。
