# PerfOverlay v1.0.2 · 微软商店版准备说明

本文只讲**本地已做完什么、提交前还差什么**。打包产物未签名、未提交。

---

## 一、本地产物（已完成）

| 项 | 值 |
|---|---|
| 包文件 | `_msix/out/PerfOverlay-1.0.2.msix` |
| 大小 | 675,413 B |
| sha256 | `b21bc415a68ee3a5e2796bfd00fae6db349bcebfa4705460df84557898efccac` |
| 包内 exe | `dist/PerfOverlay-1.0.2.exe`（sha256 `e1f5a9383321916226cf716be207bf0f99c9bc620c4c4fa84d0162ca56aa4ee2`） |
| Identity | `BillChen.PerfOverlay` / `CN=BillChen` / `1.0.2.0` / x64 |
| 包内语言声明 | `zh-cn` + `en-us`（同一个包，不按语言拆包） |
| 最低系统 | Windows 10 1809（10.0.17763.0） |
| 能力 | `runFullTrust`（桌面桥必需），未声明任何设备能力 |
| 验证 | `makeappx pack` 成功 + `unpack` 回读，6 个文件 sha256 全部一致 |

复现命令：`bash _msix/build-msix.sh`（依赖 `D:\winsdk`，脚本内已处理 MSYS 路径转译坑）。

**未做**：代码签名。商店提交不需要——微软认证后会用自己的证书重签。若想本地双击安装，需自签并导入「受信任的人」，命令见第五节。

---

## 二、语言与地区：一个产品就够，不用按语言拆

**结论：一个应用产品、一次提交、一个 MSIX 包，覆盖全球市场。** 商店把「语言」拆成三个互相关联但不同的维度，别混为一谈：

| 维度 | 在哪设 | 影响什么 | v1.0.2 怎么做 |
|---|---|---|---|
| 包声明语言 | manifest `<Resources>` | 商店页「支持语言」、Windows 运行时语言匹配 | `zh-cn` + `en-us` 写进**同一个包** |
| 商店一览语言 | Partner Center → 应用概述 → Add/remove languages | 名称/说明/截图/功能列表，每种语言一份 | 中文 + 英文各填一份 |
| 市场（地区） | Partner Center → 定价和可用性 → 市场 | 哪些国家/地区能搜到、下载到 | 保持默认全选（200+ 市场） |

官方依据（逐条核对过原文，2026-11-30）：

- 「当你的应用位于 Microsoft Store 中时，应用清单语言列表中的语言就是向客户显示的语言。」——[了解用户配置文件语言和应用清单语言](https://learn.microsoft.com/zh-cn/windows/apps/design/globalizing/manage-language-and-region)
- 「You must complete the Store listing page for at least one language. We recommend providing a Store listing in each language that your packages support, but you have flexibility to remove languages for which you don't wish to provide a Store listing. You can also create Store listings in additional languages which aren't supported by your packages.」上传包后 Partner Center 会在应用概述页自动列出包支持的语言；另有 *Additional Store listing languages* 可添加**包不支持**的语言。——[添加和编辑 MSIX 应用的应用商店一览信息](https://learn.microsoft.com/zh-cn/windows/apps/publish/publish-your-app/msix/add-and-edit-store-listing-info)
- 「默认情况下，我们将在所有可能的市场提供你的应用，包括我们以后可能添加的任何市场。」市场在「定价和可用性」页单独选，**与语言无关**。——[定义应用的市场](https://learn.microsoft.com/zh-cn/windows/apps/publish/publish-your-app/msi/market-selection)
- 英文和中文都提交时，**英文是默认提交语言**：中文对应市场的顾客看到中文 metadata，其余市场用英文 metadata。——[准备本地化解决方案](https://learn.microsoft.com/zh-cn/partner-center/marketplace/prepare-localized-solutions)
- `zh-cn` 与 `en-us` 都在商店支持清单里（Chinese Simplified / English）。——[应用包要求 · Supported languages](https://learn.microsoft.com/zh-cn/windows/apps/publish/publish-your-app/msix/app-package-requirements#supported-languages)

**为什么不用拆包**：`<Resource Language>` 是声明，不是分包。一个包声明两种语言完全合法。只有想要独立定价、独立评分/排名、独立品牌页或不同功能集时，才需要拆成多个应用产品——我们不需要。

**一个技术细节**：常规打包会把翻译资源拆成按用户语言下载的 resource pack；但官方明确说「如果用户可在应用内部动态更改语言，则默认行为不适用，应把所有语言资源装进主包」。我们是 Win32 full-trust 包，两套 XAML 字典编译进 exe，天然就是这个形态——离线可切，不联网下载资源包。——[将资源构建到应用包而不是资源包中](https://learn.microsoft.com/zh-cn/windows/uwp/app-resources/build-resources-into-app-package)

**边界**

- 不声明 `zh-hk` / `zh-tw`：应用没有繁体 UI，避免商店页写繁体、装完只有简中/英文的落差。港澳台用户走英文 listing + 英文 UI（或自己手点切换）。
- 应用内默认语言由 `L10n` 自行检测 Windows 界面语言，不依赖 Windows 的应用运行时语言列表；manifest 里 `zh-cn` 排第一只是 Windows 侧的默认值，不影响我们。

---

## 三、提交前必须改的 manifest 字段

`_msix/AppxManifest.xml` 里两处是**占位值**，注册开发者账号后按 Partner Center 实际值替换：

| 字段 | 当前占位 | 替换依据 |
|---|---|---|
| `Identity/@Publisher` | `CN=BillChen` | Partner Center → 应用 → 保留名称页面给出的 Publisher 值 |
| `Properties/PublisherDisplayName` | `BillChen` | 账号的发布者显示名称 |

`Identity/@Name` 保留 `BillChen.PerfOverlay` 即可（只要没被占用）。改完重跑 build 脚本。

**另一个命名决策（不阻塞提交，但建议先定）**：`Properties/DisplayName` 与 `uap:VisualElements/@DisplayName` 目前都是 `PerfOverlay 性能浮窗`。安装后显示的名字来自**包清单**，不是商店一览——所以英文 listing 的用户装完看到的仍是中文名。官方建议包名与各语言一览名一致。两个选择：① 改成语言无关的 `PerfOverlay`（最省事）；② 用 PRI 资源做多语言 DisplayName（要加 `makepri` 构建步骤）。目前按①的建议留给你定，没擅自改。

> 提醒：个人账号与公司账号**不能互转**。以个人名义发布就选 Individual，免费但需身份证+自拍验证。

---

## 四、功能缺口：MSIX 容器改变了什么

这是商店版和 GitHub 版的**实际行为差异**，必须在商店说明里如实写，否则审核和用户都会踩。

| 功能 | GitHub 版 | MSIX 版 | 处理 |
|---|---|---|---|
| 寄存器开机自启 | `HKCU\Run` | **失效**（注册表虚拟化） | 已用 manifest 的 `startupTask` 替代；装完默认关，用户可在「设置 → 启动」开 |
| 帧数/FPS 采集 | 首次请求管理员提权 | **不能从包内提权启动外部进程** | 走 Performance Log Users 组（现有代码已支持）；面板会提示加入该组 |
| CPU 温度 CT / PawnIO 驱动 | `Verb=runas` + `pnputil.exe` 装驱动 | **不可用**（写 `%windir%\INF` 被拦截） | 商店版 CT 会显示 `--`；建议在商店说明写明「CT 需 GitHub 版」 |
| 配置存储 | `%APPDATA%\PerfOverlay\settings.json` | 重定向到 MSIX 容器私有目录 | 与 GitHub 版配置**不互通**，属预期行为 |
| PresentMon 释放 | `%LOCALAPPDATA%\PerfOverlay\bin\<版本>\` | 重定向到容器私有目录 | 正常运行，但两版各释放一份 |
| 托盘常驻 / 浮窗置顶 / 全屏边界 | 正常 | 正常 | 无需改动 |

**决策点**：如果你希望商店版功能与 GitHub 版完全对等，CT 那块得单独做一个「不装驱动、只读 ACPI」的降级分支——那是代码改动，不是打包能解决的。当前包按「诚实降级」处理，已在商店说明草稿里写明。

---

## 五、商店素材清单（按官方规格核对）

### 截图（必需，至少 1 张，建议 4 张）

官方规格：**桌面 1366×768 或更大**、横/竖 PNG、≤50 MB、最多 10 张。

现有 `docs/` 配图实测：

| 文件 | 尺寸 | 能用吗 |
|---|---|---|
| `console-dark.png` | 1621×1170 | ✅ 可用 |
| `console.png` | 1621×1170 | ✅ 可用 |
| `screenshot.png` | 1764×624 | ❌ 高 624 < 768，不达标 |
| `overlay-dark.png` | 1964×149 | ❌ 不达标 |
| `overlay-light.png` | 1964×149 | ❌ 不达标 |

**要补**：2–3 张 ≥1366×768 的浮窗实机图（深色/浅底各一）。注意官方要求：关键文字放在图片上 2/3，底部 1/3 会被文字覆盖层占用；截图里不要加logo/营销文字。

**双语各一套**：现有 `docs/*.png` 是中文界面，只能放进中文 listing。英文 listing 要另渲染英文界面的截图（`--shot --lang en`），别把中文截图上传到英文页——审核不一定拦，但用户会困惑。

### 图标（MSIX 包内已放，商店一览另需上传）

`_msix/Assets/` 已生成：

- `StoreLogo.png` 50×50（包清单必需）
- `Square44x44Logo.png` 44×44
- `Square150x150Logo.png` 150×150
- `Wide310x150Logo.png` 310×150
- `StoreTile300.png` 300×300 ← 商店一览的 1:1 应用磁贴图标，上传这个

### 提交表单字段（6 个板块）

| 板块 | 填写要点 |
|---|---|
| 定价和可用性 | 市场=全部、受众=公共、基价=**免费** |
| 属性 | 类别=实用工具；**隐私策略 URL**：本程序不上传任何数据，可不填；若审核问起，在认证说明里写清「纯本地采集，无网络传输」 |
| 年龄分级 | 全部问卷必答 |
| 包 | 上传 `PerfOverlay-1.0.2.msix`（只有这一个包，中英文都在里面） |
| 商店一览 | **中文 + 英文各一份**：说明（≤10000 字符）、至少 1 张截图、功能列表（≤20 项，每项 ≤200 字符） |
| 提交选项 | 「认证说明」里写明：CT 降级、自启用 startupTask、需加入 Performance Log Users 组 |

说明文案可直接复用 `README.md` 的「功能/指标解释/已知限制」三节——已经精简过，符合商店对清晰度的要求。

---

## 六、本地安装自签（可选，不改系统信任根）

只在你想先在本机装一次验证时使用。**不会**改动系统受信任根证书，只导入当前用户的「受信任的人」。

```bash
SDK="/d/winsdk/App Certification Kit"
MSIX="/d/workbuddy-space/PerfOverlay/_msix/out/PerfOverlay-1.0.2.msix"

# 1. 生成自签证书（当前用户）
"$SDK/signtool.exe" sign /fd SHA256 /a "$MSIX" 2>&1 || echo "没有可用证书，跳过"

# 2. 若第 1 步报无证书，用 PowerShell 新建（在 PowerShell 里执行）：
#    $c = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=BillChen" `
#         -KeyUsage DigitalSignature -CertStoreLocation Cert:\CurrentUser\My
#    再把 $c 导出为 PFX，然后用 signtool sign /f cert.pfx /p 密码 /fd SHA256 <msix>

# 3. 导入到「受信任的人」后双击 .msix 安装
```

> 自签包只能证明「包没被篡改」，不能证明发布者身份；SmartScreen 仍会提示「未知发布者」，这是正常的。商店版本走微软重签，用户端不会有这个提示。

---

## 七、官方链接

| 用途 | 链接 |
|---|---|
| 免费开发者注册（唯一入口） | https://storedeveloper.microsoft.com |
| 账户步骤文档 | https://learn.microsoft.com/zh-cn/windows/apps/publish/partner-center/open-a-developer-account |
| 发布第一个应用 | https://learn.microsoft.com/zh-cn/windows/apps/package-and-deploy/publish-first-app |
| Win32 分发方式对比 | https://learn.microsoft.com/zh-cn/windows/apps/distribute-through-store/how-to-distribute-your-win32-app-through-microsoft-store |
| 创建提交清单 | https://learn.microsoft.com/zh-cn/windows/apps/publish/publish-your-app/msix/create-app-submission |
| 截图与图像规格 | https://learn.microsoft.com/zh-cn/windows/apps/publish/publish-your-app/msix/screenshots-and-images |
| 商店一览字段 | https://learn.microsoft.com/zh-cn/windows/apps/publish/publish-your-app/msix/add-and-edit-store-listing-info |
| 应用包要求（支持的语言清单） | https://learn.microsoft.com/zh-cn/windows/apps/publish/publish-your-app/msix/app-package-requirements#supported-languages |
| 应用清单语言 vs 运行时语言 | https://learn.microsoft.com/zh-cn/windows/apps/design/globalizing/manage-language-and-region |
| 商店一览语言管理 | https://learn.microsoft.com/zh-cn/windows/apps/publish/publish-your-app/msix/add-and-edit-store-listing-info |
| 市场（地区）选择 | https://learn.microsoft.com/zh-cn/windows/apps/publish/publish-your-app/msi/market-selection |
| 多语言 metadata 覆盖规则 | https://learn.microsoft.com/zh-cn/partner-center/marketplace/prepare-localized-solutions |
| 应用内切语言时的资源打包 | https://learn.microsoft.com/zh-cn/windows/uwp/app-resources/build-resources-into-app-package |
| Windows 应用认证套件 | https://learn.microsoft.com/zh-cn/windows/uwp/debug-test-perf/windows-app-certification-kit |
| 开发者支持工单 | https://aka.ms/windowsdevelopersupport |

---

## 八、提交前的最后检查

- [ ] 换好 Publisher（两处），重跑 build，哈希更新到第一节表格
- [ ] 确认 Partner Center 应用概述页自动带出 `zh-cn` + `en-us` 两种包语言；各填一份商店一览（中文页配中文截图、英文页配英文截图）
- [ ] 补 2–3 张 ≥1366×768 截图，**中英文各一套**
- [ ] 决定 CT 功能：接受降级，还是做 ACPI-only 分支
- [ ] 准备商店说明文案（复用 README 三节），中文/英文各一份
- [ ] 用认证套件跑一次完整检查：`appcert.exe`（需先自签+安装）
- [ ] 确认隐私策略口径：纯本地采集，无网络传输
