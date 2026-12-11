# 解析下载器 · 项目交接书

> 写于 2026-12-11 23:15。自本文件起，项目由 Codex 接手维护。
> 作者：DSH 会话（模型 deepseek-v4.1-flash）。
> 本文件放在仓库内，**改动项目前先读一遍**，尤其是第 2、3、5 章。

---

## 0. 一句话

Windows 桌面批量下载器：**X / 抖音 / B 站** 三个模块，解析页面已取回的响应，把图片与视频批量下载到本地。WinUI 3 + .NET 10，GPL-3.0-or-later。

**它不破解签名**：三个模块都只读取页面自己已经发出的响应，不生成、不计算平台的签名参数。这是产品的立身之本，不要为了「支持更多内容」去动它。

---

## 1. 你现在接手的现场

| 项 | 值 |
|---|---|
| 仓库 | `F:\parse-dl-project\parse-dl` |
| 分支 | `winui3`（远端 `origin/master` 跟踪的就是它） |
| HEAD | `7cd26eb test(自测): 接入 B 站选流决策自测` |
| 版本 | `1.9.2`（`ParseDl/ParseDl.csproj:18`） |
| 提交总数 | 296 |
| 代码规模 | 295 个 `.cs` / 63,650 行；90 个 `.xaml` |
| 工作区 | 干净（`git status` 无输出） |
| 自测 | **305 项，0 失败**（8 个段，见 §3.2） |
| 本机安装版 | `D:\app\解析下载器`，1.9.2.0 |
| 远端 Release | `v1.9.2` 是 **Latest**，asset `parse-downloader_1.9.2_x64-setup.exe`（54,031,398 B） |

**注意工作目录陷阱**：Codex 默认工作目录可能是 `F:\dsh专用会话文件夹\解析下载器`——那是**临时文件夹，没有代码**。真正仓库在上面那个路径，**每单都要用绝对路径**。

---

## 2. 五条硬约束（用户明确要求，违反会被当场纠正）

### 2.1 改完立刻 commit，禁止 git stash

> 「每次代码改动完成后必须立刻 git commit，改完一批功能就提交一次，不要攒着。」

2026-10-31 曾因随手 `git stash` 丢失 10-29～10-31 全部未提交改动（含「按文件名建文件夹」功能），靠 stash 才找回。**必须临时切状态时，先 commit 或 `git stash create` 留快照并告知用户。**

提交信息格式：`type(范围): ≤20字动作短语`，不带副标题、不带括号补充，一次提交一个主题。
示例：`fix(抖音): 修 H.264 变体丢失`、`test(自测): 接入 B 站选流决策自测`。

### 2.2 文本只用 Write/Edit 工具写，不要 shell 内联

在 bash 里内联中文或反引号会被转义吃掉（反引号当命令替换、`\b` 变退格），盘上留下 0x08 控制字节，肉眼看不出来。

**中文脚本一律落 UTF-8 文件再 `pwsh -File` 执行**；PowerShell 用 `pwsh`（7），不要 `powershell.exe`（5.1 会把无 BOM 的 UTF-8 当 ANSI 读）。

### 2.3 判据必须能判错

> 「自己写的判据要先证明会判错：逐条隔离、带负控制，不写恒真断言。永远判红与永远判绿同样危险。」

本仓库的自测全部是「判据」风格（`Check(名字, 条件, 实际值)`）。写新判据时：
- 必须能说出「实现怎么错它才会红」；
- 恒真断言等于没测（2026-12-11 就被外部复核抓到一条：`Truncated == 0` 那半边永远是 0，因为 `truncated` 从不赋值）；
- 文档里的计数**当场跑命令取**，不凭印象写。

### 2.4 破坏性操作先备份、默认空跑

清理/删除/迁移类脚本一律：先备份目标数据 → 默认 dry-run → 显式开关（如 `--apply`）才执行 → 回报成功/失败计数。

**禁止按窗口标题或进程名通配杀进程**（`Get-Process | Where-Object {$_.MainWindowTitle -like '*xxx*'}` 会误杀，2026-10-26 因此导致 DSH 反复闪退）。只能杀自己启动、已记录确切 PID 与完整路径的进程，杀前核对路径。清理文件同理，按完整路径逐个操作。

### 2.5 不弹界面请他验证；但打完包分发是默认收尾

改完代码的标准收尾是：编译 → 跑自测 → 打包安装包 → 更新本机安装版 → 视情况推 GitHub Release。
**不要**为了让他看一眼而弹窗口或置顶窗口。

---

## 3. 怎么构建、怎么验证、怎么发布

### 3.1 构建

```powershell
cd F:\parse-dl-project\parse-dl
dotnet build ParseDl/ParseDl.csproj -c Release -p:Platform=x64
```

产物：`ParseDl\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\解析下载器.exe`

**必须带 `-p:Platform=x64`**。不带时输出到 `bin\Release\...`（少一层 `x64`），打包脚本找不到。

**不要用 `dotnet publish`**：publish 产物里没有 `App.xbf` / `Pages/*.xbf`，也没有合并好的 `解析下载器.pri`，直接跑必崩（`XamlParseException`）。这是 2026-10-31 实测过的坑，`installer/build_installer_winui.py:7-15` 有完整记录。

### 3.2 自测（最重要的验证手段）

```powershell
# 跑一次离线自测，结果写到 userdata\selftest.txt 后退出
& 'F:\parse-dl-project\parse-dl\ParseDl\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\解析下载器.exe' --selftest

# 看结果
Select-String -Path '...\win-x64\userdata\selftest.txt' -Pattern 'FAIL|合计'
```

当前 8 个段、**305 项、0 失败**：

| 段 | 项数 | 内容 |
|---|---|---|
| 文件名模板 | 33 | 模板变量展开、非法字符净化 |
| 抖音名单解析 | （含在 194 内） | 分享口令、纯 ID、短链归一化 |
| 抖音模块（含实况图） | 194 | 载荷解析、变体选择、筛选、台账、多文件导入 |
| 弹幕（B 站 ASS / protobuf） | 10 | 弹幕协议与 ASS 生成 |
| B 站台账 | 26 | JSONL 追加写、tombstone、压实、迁移 |
| B 站选流决策 | 20 | 画质/编码/无音频选择规则 |
| 动态照片合成 | — | XMP 位置、EOI/视频顺序、负例 |
| X 关注列表 / X 时间线 | 22 | 关注列表分页、时间转本地时区 |
| 开发版目录锁 | — | Debug 版数据必须落在 exe 目录内 |

**`--selftest` 的数据目录已隔离到 `%TEMP%\parse-dl-selftest`**（`AppPaths.OverrideDataDirForSelfTest`），不会再写用户数据。但 `selftest.txt` 仍写回安装目录的 `userdata\`，方便查看。

> 2026-12-11 之前的旧版会污染生产数据（把 `douyin_author_dirs.json` 写成 `uid_selftest_*`），已修。**改自测相关代码时不要退回到直接写 `AppPaths.DataDir`。**

### 3.3 打包

```powershell
cd F:\parse-dl-project\parse-dl
python installer/build_installer_winui.py
```

产物：`build\dist\解析下载器_<版本>_x64-setup.exe`（约 51.5 MB）

脚本做四件事：拷 `bin\x64\Release\...` 到 `build\winui_staging`（排除 `userdata`）→ 生成卸载清单 `_uninst_files_winui.nsh` → 调 NSIS `makensis` → 复制到 `build\dist`。

**升版本要改两处**：`ParseDl/ParseDl.csproj` 的 `<Version>` 和 `installer/build_installer_winui.py` 的 `VERSION`。NSI 脚本用 `/DVERSION=` 传入，不用改。

### 3.4 更新本机安装版

安装包**不能静默装**（`os error 740 请求的操作需要提升`，审批禁用）。做法是把 staging 直接覆盖过去，不碰 userdata：

```powershell
Copy-Item 'F:\parse-dl-project\parse-dl\build\winui_staging\*' 'D:\app\解析下载器\' -Recurse -Force
```

覆盖前先确认程序没在运行（`Get-Process | Where-Object {$_.Path -eq 'D:\app\解析下载器\解析下载器.exe'}`）。

**启动开发版/安装版时禁止置顶**：不得 `HWND_TOPMOST`、不得 `SetForegroundWindow` 抢前台。用户原话：「不要让它默认置顶，这样会影响我的使用，启动默认在底部」。

### 3.5 发布到 GitHub

```powershell
cd F:\parse-dl-project\parse-dl
git -c http.lowSpeedLimit=0 -c http.lowSpeedTime=600 -c http.postBuffer=524288000 push origin winui3:master
git tag -a v<版本> -m "<说明>"
git push origin v<版本>

# Release：asset 名必须用 ASCII，中文名上传会出问题
cp "build/dist/解析下载器_<版本>_x64-setup.exe" "build/dist/parse-downloader_<版本>_x64-setup.exe"
gh release create v<版本> "build/dist/parse-downloader_<版本>_x64-setup.exe" --title "v<版本>" --notes-file <说明文件>
```

凭据：`gh` 已登录 `Chamuyi`（token 在 keyring），`gh auth setup-git` 已配好 credential.helper。
网络：直连 `github.com` / `api.github.com` 时通时不通，**推之前先 `curl -s -o /dev/null -w "%{http_code}" https://github.com` 探测**；代理 `127.0.0.1:7897` 经常是死的（`code=000`）。

---

## 4. 架构地图

```
ParseDl/
├── App.xaml.cs              # 启动入口；--selftest 分支在这里（约 172-222 行）
├── MainWindow.xaml.cs       # 导航壳；退出时调各 Store 的 ClearOnExit
├── Pages/                   # 每页一个 .xaml + .xaml.cs（约 15 个页面）
├── Controls/
│   └── TemplateEditor.cs    # 文件名模板编辑器（焦点/光标两条硬契约，见 §5.3）
├── Services/
│   ├── AppPaths.cs          # 数据目录解析（exe 同级 userdata，不可写则回落 LocalAppData）
│   ├── AppSettings.cs       # settings.json
│   ├── Aria2Engine.cs       # 下载引擎封装（aria2c 进程）
│   ├── DownloadStore.cs     # 下载队列 + 完成钩子（动态照片合成在这里被触发）
│   ├── DownloadLedger.cs    # 全局下载台账
│   ├── AutoTaskStore.cs     # 批量解析任务
│   ├── MediaMerger.cs       # ffmpeg 合并（B 站分片）
│   ├── FileNameTemplate.cs  # 文件名模板引擎（+ SelfTest）
│   ├── SelfTestSuite.cs     # 关于页的「一键自测」聚合入口
│   ├── Douyin/              # 抖音模块（20 个文件）
│   ├── Bili/                # B 站模块（20 个文件）
│   └── X/                   # X 模块
└── installer/               # NSIS 打包（在仓库根）
```

### 4.1 抖音模块（最复杂，改动最多）

| 文件 | 职责 |
|---|---|
| `DouyinInterceptor.cs` | 注入页面的 JS 拦截器；把平台原始 JSON 规范化成内部格式（`videos` / `images` / `musicUrls`） |
| `DouyinModel.cs` | 内部模型 + `ToItems()`：一条作品展开成若干媒体条目（图集按张、实况图多出配对视频） |
| `DouyinSourceResolver.cs` | 选源：按 `DouyinSource`（默认/H264/H265/质量优先/仅音频）与画质模式挑地址 |
| `DouyinLedger.cs` | 下载台账（JSONL 追加写 + tombstone + 压实） |
| `DouyinAutoStore.cs` | 自动下载的任务队列与持久化（`douyin_auto_tasks.json`） |
| `MotionPhoto.cs` | 小米动态照片合成（JPEG + XMP + MP4） |
| `DouyinModuleSelfTest.cs` | 抖音全部离线自测（194 项） |

**两条不能破的口径**（都是踩过坑换来的，见 §5.5）：
1. **视频条目的 `Variants` 里不许混入 BGM**。视频只能下视频，音频只走「仅音频」和「附带 BGM」两条路径。
2. **主地址候选只取 `bit_rate` / `default`**；H264/H265 只作为额外变体放进池子，供「下载地址（H.264）」显式选择，不参与默认地址选择。

### 4.2 B 站模块（覆盖最薄，见 §6）

`BiliApi`（接口）、`BiliDownloadPlan`（选流）、`BiliMergePipeline`（分片合并）、`BiliMergeWatcher`（遗留扫描）、`BiliLedger`（台账）、`BiliAdditional`（封面/字幕/弹幕/章节）、`BiliWbi`（签名参数）、`BiliDanmaku*`（弹幕）。

### 4.3 数据目录

`D:\app\解析下载器\userdata\`（安装版）：

| 文件 | 内容 |
|---|---|
| `settings.json` | 全局设置 |
| `douyin_settings.json` / `bili_settings.json` | 各模块设置 |
| `douyin_downloaded.jsonl` / `bili_downloaded.jsonl` | 下载台账（JSONL，无上限） |
| `douyin_auto_tasks.json` / `autotask.json` | 自动下载任务队列 |
| `download_ledger.json` / `download_queue.json` | 全局下载记录与队列 |
| `selftest.txt` | 最近一次自测结果 |

**`douyin_auto_tasks.json` 会在程序正常退出时被清空**——这是用户 2026-10-30 明确要求的（`MainWindow.xaml.cs:33-34` → `ClearOnExit`），不是 bug。代价是 298 条作者 URL 曾因此丢失且无法从本机重建，改这块前先想清楚。

---

## 5. 已知陷阱（每条都是真机踩出来的，带位置）

### 5.1 WinUI 3 布局

**「内容撑满 + 居中」只写 HorizontalAlignment 不够**（2026-10-26 连错三次）：
- `Center + MaxWidth` → 按内容宽收缩；
- `Stretch + MaxWidth` 在 ScrollViewer 里仍退化成按内容宽；
- 根因是 ScrollViewer 内容宿主对 Stretch 的测量退化，且 StackPanel 宽度由最宽子元素决定。

**可靠解法**：ScrollViewer 里放外层 Grid，用代码在 `Loaded`/`SizeChanged` 里把它的 `Width` 显式设成 `ScrollViewer.ActualWidth - Padding`，内层再 `Center + MaxWidth`；内容容器用 Grid 而不是 StackPanel。
验证判据：UIA 读元素 `BoundingRectangle`，卡片宽度应等于 MaxWidth 而非内容宽。

**ScrollViewer 默认横向滚动是「内容贴左/被截断」的根因**：默认 `HorizontalScrollMode=Enabled` 会把子内容按无限宽测量。修法三件套：顶层 ScrollViewer 补 `HorizontalScrollBarVisibility="Disabled" + HorizontalScrollMode="Disabled"`；外层包 Grid 居中；根面板 `Center + MaxWidth`。

**宽窄双形态**用「按实际宽度切换 Grid 行列定义」而不是两套 XAML：阈值 820 逻辑像素，只在 `SizeChanged` 跨越阈值时重排（避免拖动窗口每帧改集合）。

**同排控件等宽等高**：不要逐个设 MinWidth/Height，用同一套行模板——标签列固定宽（88）+ 控件列星号 + 控件高度锁死（32）。

**WinUI 3 没有公共 WrapPanel**：`VariableSizedWrapGrid` 只能按固定格子铺，`ItemsRepeater` 要配 UniformGridLayout。需要换行时自己写 `Panel`（`Pages/DouyinWrapPanel.cs`），并把布局数学抽成纯函数（`Services/Douyin/DouyinWrapLayout.cs`）以便离线自测。

### 5.2 窗口材质：不要用 WinAppSDK 合成控制器

`MicaController` / `DesktopAcrylicController` 在 Flutter runner 窗口上**无可用组合**：材质一旦真正开始合成，第一次窗口状态变化即 `0xC000027B`（STOWED_EXCEPTION，coremessaging.dll）。七组实测矩阵见项目笔记。

**可用替代**：DWM `DWMWA_SYSTEMBACKDROP_TYPE`（属性 38）+ `DWMWA_USE_IMMERSIVE_DARK_MODE`（属性 20）。读回属性=3 确认生效。代价：DWM 只有一档亚克力，`acrylic` 与 `acrylic-thin` 像素相同。

### 5.3 TemplateEditor 的两条硬契约（`Controls/TemplateEditor.cs`）

1. **插入目标不能用 `FocusManager` 现查**：点「插入」时模板框已失焦，现查会拿到按钮自己。必须在 `TextBox.GotFocus` 里记录 `_lastFocused`。
2. **光标位置必须在 `SelectionChanged` 里缓存**：WinUI 的 TextBox 失焦会把 `SelectionStart`/`SelectionLength` 复位成 0，直接读会把变量插到开头。缓存 `_caretStart/_caretLength`。

另：横向 `StackPanel` 给子元素无限宽，里面的 `TextBlock` 加 `TextWrapping` 也不会换行——面板标题这类「图标+标题+副标题」一律用 `Grid`（Auto/Auto/*）。

### 5.4 MSIX / 沙箱

MSIX 打包版跑在 AppContainer 沙箱里，没有任意磁盘目录写权限，`Directory.CreateDirectory` 会**静默失败**并回退到 `userdata\downloads`。本项目用 `WindowsPackageType=None`（非打包发布）绕开，**不要改回 MSIX**。

### 5.5 抖音：视频条目不得混入 BGM

2026-10-30 实测事故：BGM 以 `ftyp=M4A` / `handler=soun` 的纯音频落成了「主视频」文件名 `@作者_日期_标题.mp4`——文件头是 ID3，根本没有视频轨道。

修复位置：`DouyinModel.ToItems` 的 `videoKinds` 白名单（只留 `BitRate`/`DefaultAddr`）+ `allUrls` 只从 `videoKinds` 展开。
**不要**为了给 `%BGM%` 模板变量供数，把 audio 塞回视频条目的 `Variants`。

### 5.6 抖音：H264/H265 的变体池分层

2026-12-11 修：拦截器会把 `play_addr_h264` / `play_addr_265` 产出成 `Kind=H264/H265` 的变体，但 `ToItems` 原来只把 `BitRate/DefaultAddr` 放进 `Variants`，导致「下载地址（H.264）」选项永远退回第一个候选。

修法是**只扩变体池、不动主地址口径**：`videoKinds`（主地址候选）保持两类，另建 `variantPool`（四类）只赋给 `Variants`。
**以后改下载实现，必须同步 `--selftest` 判据**——这批 bug 就是「实现改了、判据没改」留下的。

### 5.7 动态照片（`MotionPhoto.cs`）

小米相册认的段顺序是：`SOI, APP1(Exif), APP1(XMP), APP5, APP2(ICC), … SOS, 图像数据, EOI, MP4`。
即：**XMP 排在 EXIF 之后（不是紧跟 SOI）**，**EOI 属于主图、必须在视频之前**，视频追加在文件最末尾。

自测里那两条结构判据就是钉这个的。改合成逻辑时把这两条一起改，否则会「自测绿了、相册不认」。

### 5.8 台账：JSONL 追加写，不做定期清理

用户裁定：抖音/B 站台账**不做定期清理、长期累积**。所以格式是 JSONL 追加写：
- 每行一条，同 id 后写覆盖前写（last-write-wins）；
- 删除写 tombstone（`{"id":…,"_del":true}`），读时跳过；
- 启动时若「总行数 > 存活记录数 × 3（B 站 ×4）」就压实一次（先写 `.tmp` → 校验行数 → 才覆盖，并留 `.precompact` 备份）。

**不要退回 JSON 全量重写**：40 万条时单次落盘 124 MB。

### 5.9 构建与截图纪律

- Flutter 侧：增量构建有时不重编译 Dart（`kernel_blob.bin` 时间戳不变），改完要 `touch` 或 `flutter clean`。
- 截图脚本**不得改窗口尺寸**——改尺寸会切换被测布局分支，截出来的不是用户看到的界面。
- 取证必须 `Graphics.CopyFromScreen`，`PrintWindow` 抓不到 DWM 合成层（同点位实测 232,232,232 vs 222,218,209）。

---

## 6. 未完成事项（按建议优先级）

### P0 — 自测接线（成本低、立刻扩大回归网）

`--selftest` 分支里还漏着 9 个已写好的自测：

| 自测 | 位置 |
|---|---|
| `AccentSelfTest.Run` | `Services/AccentSelfTest.cs:18` |
| `BiliAdditionalSelfTest.Run` | `Services/Bili/BiliAdditional.cs:362` |
| `BiliConfigSelfTest.Run` | `Services/Bili/BiliConfig.cs:366` |
| `BiliLinkSelfTest.Run` | `Services/Bili/BiliLink.cs:161` |
| `BiliTemplateSelfTest.Run` | `Services/Bili/BiliTemplate.cs:276` |
| `BiliWbiSelfTest.Run` | `Services/Bili/BiliWbi.cs:139` |
| `DouyinLayoutSelfTest.Run` | `Services/Douyin/DouyinLayoutSelfTest.cs:65` |
| `DouyinSelfTest.Run` | `Services/Douyin/DouyinSelfTest.cs:38` |
| `XHomeSelfTest.Run` | `Services/X/XHomeSelfTest.cs:104` |

另有两个特殊入口：`BiliMergePipeline.RunSelfTestAsync`（需 ffmpeg 与目录，手工异步）、`SelfTestSuite.RunAll`（关于页聚合入口）。

做法照抄 `App.xaml.cs` 现有段落（`===== 标题 =====` + 调用），一次接一两个，接完立刻编译 + 跑自测 + commit。

### P1 — B 站覆盖缺口（会直接导致下错文件/重复下载）

| 路径点 | 状态 |
|---|---|
| `playurl → BiliStream` 解析（`BiliApi.cs:537-636`） | UNCOVERED — 解析错会拿到空流或错档 |
| `view → 分P/cid` 解析（`BiliApi.cs:473-526`） | UNCOVERED — 映射错会下错分P或重复入队 |
| 台账判重/状态（`BiliLedger.cs:123-134, 266-307`） | UNCOVERED — `Contains`/`MarkPending`/`Upsert` 无测试，pending 残留会永久跳过 |
| 列表/合集 → 稿件（`BiliListApi.cs:375-413`） | UNCOVERED — 字段/分页错会批量入队错稿件 |
| 启动遗留扫描/容器（`BiliMergeWatcher.cs:69-104`） | UNCOVERED — 固定找 `.mp4` 且强制 `Container=mp4`，MKV 配置下会重复合并 |
| 合并失败重试（`BiliMergeWatcher.cs:133-158`） | UNCOVERED — 失败请求从 `_pending` 移除且不重排，m4s 会孤儿化 |
| 附加文件/轨清单（`BiliAdditionalRunner.cs:37-260`） | UNCOVERED — 封面/字幕/弹幕/章节写入与网络失败未测 |
| API 重试/风控（`BiliApi.cs:241-288, 341-382`） | UNCOVERED — 重试与 HTML 风控识别未测，瞬时失败会整条放弃 |
| 文件名/落盘目录（`BiliEnqueue.cs:21-59`） | UNCOVERED — 目录分段净化/空路径未测 |

建议先补台账判重、playurl 解析、分P映射三条——它们直接对应「下错文件/重复下载」。

### P2 — 真机验证

**B 站模块从未做过真机下载验证**（1.9.1/1.9.2 的 Release 说明里都标着这一条）。离线自测只能证明逻辑层，选流、合并、落盘必须真机跑一次。

### P3 — 历史遗留

1. **旧提交 `602f501` 在 GitHub 仍可公开访问**（曾含敏感信息），需 GitHub Support 处理或删库重建，用户尚未决定。
2. **298 条抖音作者名单已丢失**：2026-12-11 01:56 程序退出触发 `ClearOnExit` 清空，本机无备份、JSONL 台账只存 `id/t/text/user/d` 无 `sec_uid`，无法重建。磁盘下载成果完好（擦边 320 / 收藏 42 / 特殊 16 个子目录）。**需用户重新导入原名单文件**（`擦边/收藏/特殊` 三个文件）。
3. **抖音尾部 6 个作者被限流**：连续跑 298 个后页面报「服务异常」。重跑办法：把 `DouyinConfig.RequestIntervalMs` 从 800ms 调到 1500ms 以上，用只含这 6 个链接的新名单单独跑一轮。

---

## 7. 什么叫「改对了」

一个改动要算完成，必须同时满足：

1. `dotnet build -c Release -p:Platform=x64` → **0 error**；
2. `--selftest` → **0 失败，且总项数不减**（当前 305；新增判据要说明它靠什么判红）；
3. 涉及下载行为/台账格式的改动，要有**负控制**：故意把实现改错一次，确认判据会红；
4. `git commit`，信息符合 `type(范围): ≤20字动作短语`；
5. 需要发布时：打包 → 更新本机安装版 → 推 GitHub → Release 设为 Latest → 核对远端 digest 与本地 sha256 一致。

**报告口径**：给结论 + 证据（命令输出、行号、计数），不要写「已完成」「已优化」这种没有依据的话。计数当场跑命令取。

---

## 8. 快速上手清单

```powershell
# 1. 确认现场
cd F:\parse-dl-project\parse-dl
git status -sb
git log --oneline -3

# 2. 编译
dotnet build ParseDl/ParseDl.csproj -c Release -p:Platform=x64

# 3. 自测（必须是 0 失败）
& '.\ParseDl\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\解析下载器.exe' --selftest
Select-String -Path '.\ParseDl\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\userdata\selftest.txt' -Pattern 'FAIL|合计'

# 4. 改代码 → 再跑 2、3 → commit

# 5. 要发布时
python installer/build_installer_winui.py
```

---

## 9. 接手声明

- 本文件写于 2026-12-11，对应 `7cd26eb` / v1.9.2。
- 之前的全部开发历史、踩坑记录、用户裁定都在 git 提交信息与本文档里；DSH 侧的项目记忆（事件库、白板、交接账本）不再作为本项目的主记忆源。
- 遇到本文档没写、但代码里看起来「很怪」的实现，**先 `git log -S <关键词>` 找当初的提交**——这个项目几乎每个怪写法背后都有一次真机事故。
