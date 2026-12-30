# 官方签名更新

客户端按部署类型选择 winui-x64 包。后台只检查，安装由用户发起。正常一轮分别读取 `update.json`、`cores.json`、`rules.json`，不请求 GitHub REST API。自动检查沿用用户设置，默认 24 小时。自定义模式仓库另按原有逻辑检查。

## 信任配置和上线顺序

1. 独立生成程序和组件两套 ECDSA P-256 密钥。私钥只交给对应受保护环境，使用 PEM 格式。将公钥导出为 DER SubjectPublicKeyInfo，标准 Base64 编码后按 `keyId` 分别放进 `Netch.Core/Resources/update-keys.json` 的 `update`、`components` 对象。经评审后随客户端内嵌。两个对象均可保存多把公钥，不能共用密钥。空对象用于未配置的开发构建，正式发布预检会失败。
2. 保护主仓库 `v2`、发行 Tag、工作流及签名脚本。禁止未审查的分支、PR 和可任意创建的 Tag 访问签名环境。只允许经审查的 v2 和受保护发行 Tag 部署到 `netch-update-app`。组件环境 `netch-update-components` 仅允许 v2。按组织规则配置部署审核，注意定时续签也受审批约束。签名任务从 v2 获取代码，不执行旧 Tag 中的签名脚本或官网代码。
3. 程序环境仅配置 `NETCH_APP_SIGNING_KEY`，组件环境仅配置 `NETCH_COMPONENT_SIGNING_KEY`。两环境各配置 `NETCH_WEBSITE_TOKEN`，使用 netchx-org 账号细粒度凭据，限定官网仓库的 Contents 读写、Actions 只读和默认元数据读取。官网无私钥。禁止在 PR、仓库通用变量、客户端、日志和构建附件中放置私钥或 Token。
4. 先合入官网页面和主仓库代码。使用 v2 的 **Netch Update Metadata**，手动选择 `all`，填写 `release_tag=2.3.1`，不填 `build_run`。仅这一历史版本允许按固化的提交、两份公开附件摘要和长度补录。无需重新发版。首次上线前请勿向官网写入空清单、未签名示例或测试数据。
5. 确认 Pages 部署包含官网提交。检查官网及 Raw 的三份签名和有效期、双语首页、下载页、两个文件链接和更新日志。手动运行 **Check signed update freshness**，确认首轮定时同步后监控正常。完成这些步骤后才安排新版 Tag。2.3.1 及更早客户端首次升级仍可能受 API 限流影响，遇到未验证提示应取消并按官网说明手动校验。

## 清单和下载

官网前缀为 `https://netchx.github.io/updates/v1/`。备用地址为 `https://raw.githubusercontent.com/netchx/NetchX.github.io/main/docs/public/updates/v1/`。仅镜像通道只通过配置的镜像读取 Raw，不直连 WinTUN 官网。网络故障可使用仍有效的签名缓存。没有可信数据时，程序版本可从官方 API 仅供展示。签名错误、过期、回退或摘要冲突不会切换到未验证安装。

外层为 `keyId`、`payload`、`signature`。后两项均为标准 Base64。对 payload 解码得到的原始 UTF-8 字节按 SHA-256、ECDSA P-256、IEEE P1363 固定 64 字节格式验签，然后解析 JSON。三类载荷各自有 `type`、`schemaVersion=1`、单调递增的 `revision`、`generatedAt` 和 `expiresAt`。程序有效期 90 天，剩余 21 天内重新核实发布数据并续签。其他清单有效期 14 天，剩余 4 天内续签。不变内容复用原信封。缓存位于 `data/updates`，保留已签名的最高修订，即使过期也用于拒绝回退。不要删除缓存来绕过校验。旧 `data/update-cache.json` 的 API 限流和历史记录不作为安装凭据。

- **程序**绑定 Tag、提交、双语日志和两个包。稳定版使用三段版本号，预发布使用项目已有的数字后缀，如 `2.4.0-beta1`、`2.4.0-rc.2`。日志文件为 `docs/release-notes/<版本>.md`，保留 2.3.1 的两个语言标题。正文使用普通 Markdown 单行列表，避免模板、HTML、链接和代码块。预发布不改官网稳定版页面。
- **核心**每 6 小时检查一次，WinTUN 每天一次。归档摘要来自上游或同版本已评审固定值。隔离的 Windows 任务只回传已验证归档的摘要。签名任务独立重读来源，按组件维护至多 10 个已验证版本，历史从首次成功同步起积累。Mihomo、sing-box 和 Xray 执行项目生成配置测试，sing-box 同时验证同目录 libcronet.dll。tun2socks 检查版本和命令行，WinTUN 检查文件版本及导出接口，发布时间使用官网归档 Last-Modified。托管环境没有 Npcap，pcap2socks 仅接受已审查的固定二进制。新版本须在具备 Npcap 的环境验证后更新固定记录。失败的组件保留上次结果并标记过时，过时超过 14 天不再提供该记录。全部失败不续签。检查时间保留在签发时，内容未变时不单独刷新。
- **规则**跟随 v2 的 `Storage/mode-v2` 和每 6 小时的 PAC 检查。模式直接读取 Git blob，保留原始字节、路径、长度和 SHA-256。PAC 绑定发布 Tag 和三个文件的上游摘要。自定义 PAC、第三方规则和本地 ZIP 不享受官方签名保证。

## 发布、监控与恢复

- 仅 **Netch Release CI** 构建和发布正式或预发布版本。分支演练不发布。正式任务先核验信任配置、已上线清单、受保护引用及版本。构建记录将 Tag 提交与两份包的长度、摘要绑定。Publish 在草稿中核对齐全再公开，校验公开附件和正文后调用 v2 的元数据工作流。Actions 内部构建产物用于失败重试，Release 仍只有两个 7z。
- 附件上传中断时，在原始 Run 重跑失败的 Publish 任务。它复用原包，只补缺失附件，遇到同名不同摘要会停止。已公开且校验成功后，如签名或 Pages 失败，单独重跑失败任务或在 v2 手动选择 `update`，填原 Tag 和原始 Release CI 的 Run ID。须在原构建记录过期前完成。若官网提交已存在且 Pages 部署失败，在官网重跑对应部署，检查实际线上内容。不要重打已发布版本。
- 手动选择 `cores` 或 `rules` 可分别重试。使用 `update` 且留空 Tag 时只检查当前通道及续签。同步基于官网最新 main，普通推送冲突时重新取最新内容、验签和生成，最多尝试四次。页面结构不匹配时停止，先审查手工改动。
- 为监控工作流和元数据工作流启用失败通知。监控每天检查调度是否开启、最近一次定时任务是否在 24 小时内完成、各清单最近一次同步是否成功、清单是否还剩 3 天以上及核心是否缺失或过时。若整个仓库的定时任务或 Actions 停用，仓库自身不能发出告警，需由仓库外独立监控在线过期时间及任务心跳。恢复 Actions 后手动运行同步，再核对线上结果。
- 回滚模式内容时，在 v2 提交恢复已验证内容的新提交，生成更高修订。程序和核心不能降低版本或改写同版摘要，需以更高版本发布恢复内容。PAC 使用新的上游 Tag。不要回退官网清单文件。轮换时先发布同时内置现用和备用公钥的客户端，确认覆盖后切换私钥，再逐步移除旧公钥。旧客户端没有新公钥时需要手动升级。

## 本地验证

运行 `node --test Other/updates/sync.test.mjs` 和 `dotnet test Tests/Tests.csproj -c Release -p:Platform=x64`。固定跨语言公钥与向量只在 Tests 中。离线演练使用已保存的公开 Release JSON 和 WinTUN 网页及响应头，参数依次为采集目录、官网工作目录、尚不存在的输出目录。脚本在内存中生成临时密钥，使用模拟兼容性回执，网页改动只写入输出副本。

```powershell
node Other/updates/dry-run.mjs $captures ../NetchX.github.io $newOutput
$env:NETCH_TEST_VECTORS = $newOutput
dotnet test Tests/Tests.csproj -c Release -p:Platform=x64 --filter FullyQualifiedName~UpdateFeedTests
```

仅对测试进程设置向量目录。演练输出禁止上传官网或放入客户端。官网使用 `npm run build` 验证。
