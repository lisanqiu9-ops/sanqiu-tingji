<p align="center">
  <img src="assets/icon.svg" width="112" alt="三秋听记">
</p>

<h1 align="center">三秋听记 SanqiuTingji</h1>

<p align="center">
  <b>Windows 本地离线 AI 会议助手：听得懂、分得清、写得好。</b><br>
  开会时它在旁边听：电脑声音与麦克风双通道实时转写、声纹区分发言人、原声回放逐句校对，<br>
  会后按模板自动整理会议纪要与待办，支持多版本对比与一键导出 Word / Markdown。
</p>

<p align="center">
  <a href="https://github.com/lisanqiu9-ops/sanqiu-tingji/releases/latest/download/SanqiuTingji-Setup.exe"><b>⬇ 下载 Windows 安装包</b></a>
  &nbsp;·&nbsp;
  <a href="https://github.com/lisanqiu9-ops/sanqiu-tingji/releases/latest/download/SanqiuTingji.App-win-Portable.zip">免安装便携版</a>
  &nbsp;·&nbsp;
  <a href="https://tingji.liwu.dpdns.org">官网 / 国内直连</a>
  &nbsp;·&nbsp;
  <a href="https://github.com/lisanqiu9-ops/sanqiu-tingji/releases">所有版本</a>
  &nbsp;·&nbsp;
  Windows 10 / 11（x64）· 免费开源
</p>

<p align="center">
  <img src="docs/images/main-notes.png" alt="会议记录：AI 按项目周会模板写好的纪要，议题时间线、进展、风险、结论和待办">
</p>

## 它是做什么的

线上开会、线下讨论、听分享，或者只是不想边开会边记笔记的时候，打开三秋听记就行。它不需要接进任何会议软件：**电脑里放出来的声音它都能听**，腾讯会议、飞书、钉钉、Zoom、Teams、网页会议、直播和视频都可以。**麦克风也同时在听**：你自己说的话、会议室里围着麦克风讨论的人，和电脑里对方的声音一起记进同一份逐字稿，线上线下的会都不漏。

| | |
|---|---|
| 🎧 **本地转写 + AI 上下文精校** | 同时收听电脑和麦克风，默认「中文 / 中英混合优先」本机离线高速转写（支持按需切换语言与可选翻译）；会后可一键用已配置的本地 CLI 或云端大模型仅对逐字稿文本做上下文纠错，保留原识别文本可随时还原 |
| 👥 **分清谁在说话** | 按声音把每个人分开（发言人 1、2…），抢话、接话也能在换人处切开；会后再用整场录音校对一遍。可以改成真名（支持同名自动合并与无损拆回），AI 也会从对话里猜名字 |
| 🔊 **原声回放与逐句校对** | 支持 16kHz M4A 轻量压缩保存会议原声，逐字稿与原声双向定位播放；可随时单独清理录音，保留文字与纪要 |
| 📝 **AI 会议纪要与多版本对比** | 支持云端大模型、本地 CLI 桥接与手工工坊整理纪要，自动梳理议题时间线、结论和待办（带负责人和截止日期），并支持多版本保留与双栏对比 |
| 🧩 **纪要模板** | 周会、站会、需求评审、技术方案评审、客户拜访、面试、复盘……18 个内置模板，也能自己做 |
| 📖 **词库与就地纠偏** | 人名、产品名、行业术语录一次（支持分类管理与内置行业词库），识别错了自动改对，翻译和纪要也按你的写法和译法来 |
| 🔒 **隐私** | 语音识别、分辨说话人都在你的电脑上完成，会议录音不上传 |

## 看看它的样子

### 导入录音、视频和视频链接

会议记录左上角点击「导入音视频」，选择本地 WAV、MP3、M4A、MP4 等音视频文件，或粘贴视频链接。识别复用已下载的 SenseVoice、Silero 和 CAM++ 模型，无需播放文件，支持取消。完成后记录保存在「未分组」，可查看逐字稿、修改发言人、搜索、生成纪要和导出。

本地文件通过 Windows 自带解码器读取音轨，可用格式取决于系统安装的编解码器。视频链接支持直接粘贴网页链接或带标题的 B 站 / YouTube / 抖音分享文案（自动校验并提取链接），使用 [yt-dlp](https://github.com/yt-dlp/yt-dlp) 下载音轨，首次使用会自动下载官方 Windows 工具并验证官方 SHA-256，并自动检测本机已安装的 JS 运行时（`deno` / `node` / `bun`）透传给 yt-dlp 以兼容 YouTube 解析。已安装 FFmpeg 时自动提取为 WAV；未安装 FFmpeg 时优先直下 Windows 原生可解码的单流音轨（如 B 站常见的 `.m4a`），仅当视频仅提供需转码的格式时才需要安装 FFmpeg（例如 `winget install Gyan.FFmpeg`）。针对 YouTube（代理出口登录验证）、B 站大会员或抖音等受限站点，可在「导入音视频 → 站点 Cookie」中按需配置 Netscape 格式的 `cookies.txt` 文件（推荐，仅本机以临时副本传给 yt-dlp，不修改原文件、不上传、不记入日志）或指定本机浏览器（推荐 Firefox；Windows 版 Edge/Chrome 127+ 受应用绑定加密与锁库影响可能读取失败）。后台导入失败会在左侧栏保留可手动关闭的失败提示卡片，并区分站点限制、Cookie 过期或格式异常。下载音轨在导入结束或取消后清理。B 站链接遇到 HTTP 412 时会自动绕过代理直连重试一次。

<p align="center">
  <img src="docs/images/media-import.png" width="440" alt="导入音视频：支持本地文件、B 站 / YouTube / 抖音视频链接与站点 Cookie 配置">
</p>

### 开会时：实时面板

单击任务栏右下角的三秋听记图标，会弹出实时面板，点「开始收听」才开始收听，不会一点就录。开会时电脑声音和麦克风同时收听、分开识别：视频里的人在说、你在旁边也说，两边的话都会记下来；用音箱外放时，麦克风收到的回声会按内容自动去掉，同一句不会记两遍。在「设置 › 收听与识别」里可以指定用哪个麦克风，或者关掉麦克风只听电脑。右键图标是常用入口的菜单。

临时休会或有一段讨论不想记录时，可在主窗口、实时面板或托盘右键菜单暂停收听。暂停期间不录入新声音，收听计时也会停住。点「继续」后接着记在同一场会议里；如果会议已经结束，可直接点「结束收听」保存。

<p align="center">
  <img src="docs/images/panel-ready.png" width="320" alt="实时面板：点「开始收听」开始收听">
  &nbsp;&nbsp;
  <img src="docs/images/tray-menu.png" width="200" alt="托盘右键菜单">
</p>

开始收听后，屏幕边上会出现浅色液态玻璃实时面板：顶部显示收听状态与计时，下面实时滚动逐字稿（原文及可选译文对照），每句标出是谁说的、几点说的，右上角可随时切换「对方看不到 / 共享中可见」隐私状态。**底部自带紧凑快记条**：听到关键指标、屏幕 PPT 数字或领导拍板时直接敲一行回车存入（`Shift+Enter` 换行，`Esc` 退出），自动绑定当前会议时刻并以暖琥珀微卡落入实时流；平时滚动或暂停绝不抢会议焦点，仅点进快记框时临时激活中文输入法，存完或按 `Esc` 立即把焦点归还给原会议/PPT 窗口，配合「对方看不到」在共享屏幕时可隐身速记。**点发言人的名字就能改名**，这场会里这个人的话和纪要都会换成新名字。两个人快速对话、中间不停顿时，三秋听记会在句子结束、声音变了的地方切开；会议结束后自动保存并用整场录音把发言人再校对一遍（可在「设置 › 收听与识别」里开关，并在「设置 › 通用」里控制是否保留 16kHz M4A 会议原声录音）。

<p align="center">
  <img src="docs/images/panel-lines.png" width="380" alt="实时面板：收听中实时逐字稿与底部快记">
  &nbsp;&nbsp;
  <img src="docs/images/panel-ended-shared.png" width="380" alt="实时面板：结束后已保存、共享隐私与会后补充">
</p>

<p align="center">
  <img src="docs/images/speaker-name.png" width="340" alt="在实时面板里点发言人的名字改名">
</p>

不想要面板的话，也可以换成屏幕底部的悬浮字幕：

<p align="center">
  <img src="docs/images/subtitle.png" width="760" alt="悬浮字幕">
</p>

### 开完会：纪要和逐字稿

每场会议自动存一份记录，直接列在所属分组下面，可以搜索。纪要里的时间都是**真实时间**：议题标会上的钟点，「周五前」「下周一」会换算成具体日期；待办事项带负责人和截止日期，点击「导出」可选择 Word 文档（.docx）、Markdown 或文本。Word 文档包含纪要、待办表格、发言人和双语逐字稿。

纪要和逐字稿支持按段拖选文字、复制。左侧搜索框同时搜索标题、纪要、原文、译文和手记，自动切换页签、滚动到匹配位置并高亮；用上下箭头或 Enter / Shift+Enter 查看前后匹配。发言人区始终保持一行，点击「管理发言人」可搜索姓名、改名，人数多时名单独立滚动。

每场会议都配有独立的**「我的手记」**页签（支持会中隐身浮窗速记，也支持会议结束后或导入音视频后随时补写、整段粘贴 PPT / 群消息、原地编辑和删除；点击带时刻的手记可直接跳转原声回放）。调用在线云端 API、本地 CLI 或手工工坊生成纪要（含长会议分段汇总）时，AI 会把你的手记作为高优先依据纠偏识别噪音并兜底覆盖关键结论，同时尊重不确定边界——带「？」的个人疑问只归入待确认/风险项，不误升级为已定结论；生成的纪要条目会标出可点击的「手记 N#」溯源胶囊，改完手记后自动提示生成新版本以便与旧版对比。导出正式 Word《会议纪要》时仅输出融合后的洁净正文，不附带零碎手记草稿。

<p align="center">
  <img src="docs/images/main-memos.png" alt="我的手记：会中速记与会后补充统一管理，点击时刻可跳转原声">
</p>

左侧按「分组 → 会议」展示，点击分组箭头可展开或折叠。原先没有分组的历史会议自动放在「未分组」下面；自定义分组的「⋯」菜单可改名，空分组可以删除，含会议的分组需要先移出或删除会议（包括已归档会议）。「未分组」作为默认分组保留。

会议的「⋯」及右键菜单支持移动分组、归档、恢复和删除。移动分组的子菜单里有「＋ 新建分组」，创建后会把会议移入新组，左侧分组标题旁的「＋」可直接建组。「未归档 / 全部 / 已归档」切换查看和搜索范围，「全部」包含归档会议，恢复时会回到原分组。

会后整理完整纪要时，云端 API 不再人为附加 `max_tokens` 输出上限，也不关闭模型原生思考能力，完全按所选模板规格发挥模型完整能力（若服务端默认输出上限偏小导致截断，会自动读取 `/models` 声明的最大输出上限重试；若 `json_object` 模式返回空正文，会自动改用纯提示词 JSON 重试）。主流 128K+ 平台单次可整场处理约 100,000 字符（DeepSeek V4、Gemini 等百万上下文模型可达 320,000 字符）；更长会议才按需分块合并（最多两路并发，且大窗口不再硬压字数；小模型返回 400/413/422 时自动阶梯降级），保留原始行号、时间与模板全部栏目。分块或合并失败时保留原纪要。手动点「生成纪要」或「生成新版本」后，可在当前会议查看准备、分段/合并及保存状态，或点「取消」中止任务。只有写入会议文件成功才显示保存提示；取消和失败另行提示，不用猜是否需要重试。

每场会议支持**多版本纪要保留与双栏对比**（独立按需存储在会议目录 `notes-versions.json` 中，兼容旧版单纪要无感懒迁移）：通过在线云端 API、本地 CLI 或手工工坊再次生成时，不再覆盖原稿，而是保留原「当前采用版」并自动切到新版本预览，附带「对比原版 / 采用此版」操作条。仅 1 版时低调展示来源与耗时；2–4 版以液态玻璃胶囊切换，≥5 版或窄窗自动收进下拉菜单；切换模板若已有历史版本会轻提示防重复消耗 token。点击「⇄ 对比」可打开独立液态玻璃双栏对比窗，左右两栏各自按原模板顺序干净展示（不插虚线空框），支持左右互换、指标横评、按共有模块一键对齐滚动与双栏联动滚动；预览非采用版时支持自定义标签、防误删保护与导出提醒（默认文件名自动附加 `_vN`）。

<p align="center">
  <img src="docs/images/notes-weekly.png" width="560" alt="完整的会议纪要：议题、进展、计划、风险、结论、待办、术语">
</p>

开启 AI 翻译后，逐字稿支持双语对照。外国同事说英文，你说中文，都能看懂：

<p align="center">
  <img src="docs/images/main-lines.png" alt="双语逐字稿，按发言人区分">
</p>

### 纪要模板中心

不同的会关心的东西不一样：周会看进展和风险，评审会看结论和待澄清问题，客户拜访看需求和承诺。选一个模板，AI 就按它的结构写；也可以复制一份，改成你们团队自己的格式。

<p align="center">
  <img src="docs/images/templates.png" alt="纪要模板中心">
</p>

### 词库：专有名词不再写错

识别模型不认识的人名、产品名、行业术语，录进词库一次，之后每场会议都按你的写法来：

- **识别后自动改对**：你列出的「常被听成」的写法一律替换；读音相同的错字也会改（「洗败」→「惜败」），两个字的词要读音完全相同，三个字以上可以容忍 zh/z、n/l、前后鼻音这类口音差别（也可在「设置 › 收听与识别」开启方言与口音增强纠错）。实时字幕、逐字稿和导入的音视频都生效。
- **翻译按你的译法**：「网关」固定译成 gateway，AI 翻译同样遵守。
- **纪要按你的写法**：AI 写纪要时拿到词库，不会把名字写成别字。
- **越用越准**：逐字稿里选中认错的字，可原地纠偏并加入词库，以后都按新写法改，还能顺手把这场会议里同样的错字全部改掉；AI 写纪要时发现的听错的人名和术语，在「人名与术语」里点「加入词库」就收下了。
- **分类管理与内置词库**：词条支持按项目/领域分组管理（内置电网、新能源算电、投标工程、河南方言等参考词库），每组可以设成只在某些纪要模板的会议里用，别的会议不受影响。
- **疑似认错时让 AI 核对**（默认关闭）：一句话里有读音接近词条、但没到自动替换程度的字（「快越星球」之于「快乐星球」）时，才让大模型判断；只采纳改成词库写法的改动，改了别的字一律不要。实测 2 小时访谈约 1% 的句子会触发。
- **看得见改了什么**：被词库改过的字在逐字稿里带虚线下划线，鼠标停上去显示原来识别成什么。
- 窗口里可以「试一试」，输入一句话立刻看会被改成什么；支持按分类导入导出，一行一条（`正确写法<TAB>常被听成|…<TAB>译法<TAB>说明`），方便团队共用一份行业词库。

<p align="center">
  <img src="docs/images/glossary.png" width="760" alt="词库：正确写法、常被听成、译法、说明，以及试一试">
</p>

### 字幕翻译与 AI 引擎

三秋听记不调用第三方免费网页机翻。未配置 AI 引擎时，本地语音转写、声纹区分发言人、原声回放、导入音视频与会议记录管理均可正常离线使用；在「设置 › AI 引擎」接入大模型或本地 CLI 后，即可开启 AI 会议纪要与可选字幕翻译：

- **在线大模型 API**：选平台、填 API key 就能用，Base URL 会自动填好，模型列表一键获取。内置 DeepSeek、阿里云百炼（通义千问）、火山方舟（豆包）、Kimi（月之暗面）、智谱 GLM、OpenAI、Google Gemini、硅基流动、UCloud、MiniMax、腾讯混元、百度千帆、蚂蚁百灵、OpenRouter、本地 Ollama，以及任意 OpenAI 兼容接口。
- **本地 CLI 桥接与手工工坊**：支持免 API key 调用本机已安装的 AI CLI 工具生成会议纪要，也支持导出提示词与导入纪要结果。
- **本地 Ollama**：在「设置 › AI 引擎」添加服务并选择「本地 Ollama」，Base URL 可填 `http://localhost:11434`、局域网地址（例如 `http://192.168.1.20:11434`）或完整兼容接口地址；根地址会自动补全 `/v1`，API key 可留空，拉取已下载模型后点击「保存并验证」。

<p align="center">
  <img src="docs/images/settings-ai.png" width="560" alt="AI 引擎设置">
</p>

## 安装和上手

界面支持简体中文和 English，默认跟随系统。在「设置 › 通用 › 界面语言」选择后立即生效，已打开的窗口和托盘菜单同步更新。字幕翻译与纪要输出语言可以分别设置。

1. 下载 [**SanqiuTingji-Setup.exe**](https://github.com/lisanqiu9-ops/sanqiu-tingji/releases/latest/download/SanqiuTingji-Setup.exe)（国内访问不便可用 [官网直连下载](https://tingji.liwu.dpdns.org/download/SanqiuTingji-Setup.exe)），双击安装，可以自己选安装位置。安装向导支持高 DPI 缩放和说明文字自动换行。不需要管理员权限，也不用另装 .NET。
2. 第一次打开会下载约 260 MB 的本机识别模型（优先走 ModelScope 国内高速源与自有边缘代理，支持同源自动断点续传，也可点「导入本地模型…」直接离线导入 `models` 文件夹），下载或导入完成后自动做 SHA-256 校验。
3. 开会时单击任务栏右下角的三秋听记图标，在弹出的面板上点「开始收听」（或者点主界面的「开始收听」），字幕就出来了。想单击图标就直接开始，在「设置 › 通用」里打开对应开关。
4. 想要 AI 纪要：在「设置 › AI 引擎」里配置本地 CLI，或选一个大模型平台填上 API key。

三秋听记会自己检查新版本：每 6 小时优先从国内直连源（`tingji.liwu.dpdns.org`）检查一次，不可达时自动回退到 GitHub Releases。发现新版本时弹窗告诉你更新了什么，点「立即更新」才下载并重启，点「下次提醒」就先不管；也可以在「设置 › 通用」里点「检查更新」。

<p align="center">
  <img src="docs/images/update.png" width="420" alt="发现新版本弹窗">
</p>

> 也有免安装版 [**SanqiuTingji.App-win-Portable.zip**](https://github.com/lisanqiu9-ops/sanqiu-tingji/releases/latest/download/SanqiuTingji.App-win-Portable.zip)（[官网直连下载](https://tingji.liwu.dpdns.org/download/SanqiuTingji.App-win-Portable.zip)），解压到任意文件夹就能用，同样会自动更新。

## 隐私：什么会离开你的电脑

| 内容 | 去哪里 |
|---|---|
| 会议声音、录音 | **不离开电脑**。语音识别、分辨说话人与原声留存都在本机完成 |
| 识别出的文字 | 仅在开启 AI 翻译、AI 逐字稿精校或生成纪要时，发给你自己配置的大模型或本机 CLI |
| API key | 只存在本机，用 Windows DPAPI 加密保护，只有当前 Windows 账号能读取 |
| 版本检查与公告 | 只读访问 `tingji.liwu.dpdns.org`（回退 GitHub Releases），不上传任何会议内容 |

## 数据放在哪

| 内容 | 位置 |
|---|---|
| 设置、会议记录（`Sessions\<id>\session.json`、多版本纪要 `notes-versions.json`、原声录音 `audio.m4a`） | `%APPDATA%\SanqiuTingji` |
| 自定义分组与归档状态 | `%APPDATA%\SanqiuTingji\Sessions\organization.json` |
| 各 AI 服务的 API key（每个服务一个文件，DPAPI 加密，只有当前 Windows 用户能解开） | `%APPDATA%\SanqiuTingji\keys\` |
| 识别模型、调试日志（日志里没有对话内容和 key） | `%LOCALAPPDATA%\SanqiuTingji` |

## 开发

需要 .NET 8 SDK。README 里的截图可用演示数据生成：`SanqiuTingji.exe --snapshot <目录> --demo`。

```powershell
dotnet build SanqiuTingji.sln
dotnet test tests/SanqiuTingji.Tests                           # 单测
dotnet run --project src/SanqiuTingji -- --show main           # 运行；--listen 启动即收听，--show main|settings|setup
                                                               # --feed <音频> 用文件代替系统声音；--snapshot <目录> 把各窗口渲染成 PNG
powershell -File scripts/package.ps1                           # 本地打包：artifacts\SanqiuTingji-Setup.exe 安装向导 + 免安装 zip
powershell -File scripts/release.ps1 1.0.24                    # 发版：改版本号、测试、打 tag 推送；GitHub Actions 打包并发布 Release
```

不带界面检查引擎：`tools/SanqiuTingji.Cli`

```powershell
sanqiu-cli models                                              # 下载 / 校验模型
sanqiu-cli transcribe <音频>                                   # 整段识别一次
sanqiu-cli listen <音频> [目标语言]                             # 在文件上跑完整的听写 + 翻译链路
sanqiu-cli loopback <音频> [目标语言]                           # 在扬声器上播放，同时采集系统声音识别（真实路径）
sanqiu-cli translate <文本> <源> <目标>
sanqiu-cli dialog <输出.wav>                                   # 用两个 Windows 语音合成一段两人对话（测发言人区分）
sanqiu-cli micusers                                            # 查看正在使用麦克风的会议软件
sanqiu-cli sessions                                            # 列出本地会议记录
sanqiu-cli notes-prompt <会议ID> [模板|-] [输出文件]             # 导出纪要提示词
sanqiu-cli notes-import <会议ID> <回复文件> [模板]               # 导入外部生成的纪要结果
sanqiu-cli export <会议ID> [docx|md] [输出目录]                 # 导出会议记录
```

目录：

```
src/SanqiuTingji.Core   引擎，不含界面：采集、识别、发言人区分、翻译、AI 服务（OpenAI 兼容 + 本地 CLI）、纪要、会议记录、原声存储
src/SanqiuTingji        WPF 界面：托盘、实时面板、悬浮字幕、会议记录、原声回放、多版本对比、设置、首次引导向导
installer/              Windows 安装向导（SanqiuTingji.Setup）
site/                   官网落地页与 Cloudflare Worker 国内直连下载/更新代理
tests/                  单测（SanqiuTingji.Tests）
tools/                  命令行检查工具（SanqiuTingji.Cli）
scripts/                打包与发版脚本（package.ps1 / release.ps1）
```

## 致谢与许可

Apache-2.0，见 `LICENSE`。本项目为基于开源项目 [会译 (HuiYi)](https://github.com/LingyiChen-AI/huiyi)（Apache-2.0）独立维护的衍生版本；上游部分处理逻辑（大模型调用约定、纪要提示词、断句合并、会议结束判断、发言人聚类规则等）移植自开源 macOS 应用 [Cicada](https://github.com/wquguru/cicada)（Apache-2.0）。三秋听记与上述项目无隶属关系，移植内容与第三方组件的完整清单见 `NOTICE`。
