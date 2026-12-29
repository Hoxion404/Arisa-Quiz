# Arisa Quiz ???????

**评审人：设计者（软件研发部，技术架构与代码评审）**  
**评审日期：2026-12-08，中国时间**

**结论：M1 RC1 暂缓签收。** 候选 ZIP 早于本轮补丁，截至本次复核，桌面补丁仍有一处 WPF 编译错误。核心测试通过 2 项，包内 SQLite 可用，RC1 旧档可在补丁源码中读回。创建会话在写回执失败后会留下正式存档，再试会产生第二轮。目录升级、历史作答回看和坏档标识仍需收口。验收者另行运行实际窗口。

## 评审基线与检查结果

- 候选包 `release/m1-rc1/离线刷题-M1-rc1-win-x64.zip`，修改时间 16:32:02，SHA-256 `448F2CD065774D2B45A3FEC98F4E0D01989E6CD94A21FA1F5AE2C1757630C98C`。ZIP 411 个条目通过 CRC 核验。包内 DLL 与各自 Portable PDB 的调试 ID 一致。对照源码校验值确认 `Models.cs`、`QuizApplication.cs`、`IntegratedPages.cs`、`MainWindow.xaml.cs` 都早于所审补丁副本。
- 评审副本按修改时间及 SHA-256 前 12 位定位。Contracts `Models.cs` 16:34:28／`F74897FEEC90`，Core `QuizApplication.cs` 16:43:20／`38620998B26F`，Desktop `IntegratedPages.cs` 16:47:10／`D9CECDE4CCCA` 与 `MainWindow.xaml.cs` 16:40:03／`72A06D77C9B6`，核心测试 `CoreFlowTests.cs` 16:42:34／`9E0BB9E0DC83`。以下源码行号以这组文件为准。
- 使用项目内 .NET SDK 10.0.404，在临时源码副本运行 `dotnet test tests/QuizApp.Core.Tests/QuizApp.Core.Tests.csproj`（2 通过）及 `dotnet build src/QuizApp.Desktop/QuizApp.Desktop.csproj`（1 错误）。测试和故障复验分别使用新建隔离数据根。正式项目只交付本评审。
- ZIP 声明 `win-x64`，实际检查应用宿主、CoreCLR、WPF 原生库与 `e_sqlite3.dll` 的 PE 机器类型均为 AMD64。包内带 .NET 和 Windows Desktop Runtime 10.0.15、SQLite 原生库及提供程序。独立探针用包内运行时、Core 和 Contracts 在 Win11 x64 Build 26200 实际写库并查询出 SQLite 3.53.3，进程模块指向 ZIP 解压目录的 `e_sqlite3.dll`。应用仍依赖 Windows 自带的 UCRT、Win32 与图形组件。断网干净机器双击、窗口交互及强退后的界面验收由验收者取证。 [桌面项目](../src/QuizApp.Desktop/QuizApp.Desktop.csproj#L3) · [SQLite 依赖](../src/QuizApp.Core/QuizApp.Core.csproj#L3)

## 共同技术契约与已分派补丁

| 核对项 | 已确认的状态、影响与复验 |
| --- | --- |
| 范围与章归属 · M04、R02 | 源码已有末尾可空 `LibraryTree.ChapterBankIds`，开始页按选中题库筛章。隔离 B1／B2 有 5 个映射。合成另库复用章节 ID 时，当前导入返回 `IMPORT_CONFLICT`。历史数据库若已存在重号，映射保留首个归属，后一个库可能少章。首版升级需识别旧重号并给出修复提示。复验切换两库、父子章重叠、根题和空范围，并带一份旧重号副本。 [合同](../src/QuizApp.Contracts/Models.cs#L34) · [Core](../src/QuizApp.Core/QuizApplication.cs#L75) · [开始页](../src/QuizApp.Desktop/IntegratedPages.cs#L36) |
| 不定项与必填校验 · M05、M07 | 补丁源码只有单选强制互斥。核心测试验证不定项一项、重复 ID 去重及乱序多项，空选、未知选项、单选多项、空白填空按校验失败处理。RC1 桌面源码仍会取消不定项的第二个选项。复验重打包后的 B1 Q03 和 Q06，确认单项及多项分别可提交并按集合判分。 [桌面](../src/QuizApp.Desktop/IntegratedPages.cs#L135) · [核心测试](../tests/QuizApp.Core.Tests/CoreFlowTests.cs#L47) |
| 草稿、导航与关闭 · M06 | 补丁已有 650 ms 草稿防抖、更新后采用回执版本、普通关闭冲刷。旧包缺少完整链路。当前仍有草稿丢失分支，见 M1-03。 [草稿与导航](../src/QuizApp.Desktop/IntegratedPages.cs#L199) · [关闭](../src/QuizApp.Desktop/MainWindow.xaml.cs#L42) |
| 题干图与解析图 · M02、M05、M09 | Core 存档含两类图片字节，`PracticeItemView.Prompt.Assets` 按 `StemMedia`／`Feedback.ExplanationMedia` 共享资产索引。补丁桌面已按 ID 取图，实际显示须先排除编译阻断。复验提交前只出现题干图，提交后出现解析图，修改现题图片后旧档仍显示旧图。 [合同](../src/QuizApp.Contracts/Models.cs#L40) · [快照](../src/QuizApp.Core/QuizApplication.cs#L86) · [桌面](../src/QuizApp.Desktop/IntegratedPages.cs#L132) · [解析图](../src/QuizApp.Desktop/IntegratedPages.cs#L157) |
| 错题聚合与逐次提交 · M10 | `WrongDetailDto` 已加末尾可空 `SubmittedAnswer`、`SessionTitle`。新明细保存两字段，旧明细仍可读，原档可读时会补齐。目录事务按题目及 `(sessionId, questionId)` 去重，当前页面按题目分组。逐次完整快照仍缺，见 M1-06。 [合同](../src/QuizApp.Contracts/Models.cs#L51) · [保存和补齐](../src/QuizApp.Core/QuizApplication.cs#L111) · [显示](../src/QuizApp.Desktop/IntegratedPages.cs#L253) |
| 星标与错题独立 · M11 | 隔离核心检查从一轮添错题和设星，从另一轮对同题取消星，收藏从 1 变 0，错题明细保持 1。两个动作写不同表。需对新 ZIP 复验两轮回看和题目状态。第 500 条后的星标查询见首版缺口。 [错题与收藏写入](../src/QuizApp.Core/QuizApplication.cs#L111) · [练习星标](../src/QuizApp.Desktop/IntegratedPages.cs#L168) |
| 会话更新、快照、坏档 · M08、M09、M12、M13 | 实测 `UpdateAsync` 同 ID 重放版本均为 1、异请求返回 `OPERATION_CONFLICT`、新 ID 旧版本返回 `STALE_VERSION`。在 `ops` 写入前让数据库报错，回读仍为版本 0、草稿空、回执 0 条。已结束会话提交被拒。破损正式文件保留并返回 `Corrupt`，临时文件未出现，其他档可打开。RC1 创建的随机轮在新版仍保持原 ID、题序、位置、旧判题和两图。正式文件创建、列表标识和只读回看有独立缺陷，见 M1-02、M1-04、M1-05。 [更新事务](../src/QuizApp.Core/QuizApplication.cs#L98) · [列档](../src/QuizApp.Core/QuizApplication.cs#L92) · [快照回归](../tests/QuizApp.Core.Tests/CoreFlowTests.cs#L30) |

## M1 阻断与复验要求

### M1-01 · 阻断 · 候选包滞后，补丁源码编译失败（M01、M02、M05）

16:41:40 源码出现 `MemoryStream` 与 WPF 附加属性两处编译错误。16:47:10 源码已补 `System.IO` 并调用 `AutomationProperties.SetName`，隔离编译仍报 CS0103，因为缺少 `System.Windows.Automation` 命名空间。现 ZIP 使用补丁前源码，核心测试结果仅对应评审副本。最小修复是导入所需命名空间或使用限定名，并在 `BitmapCacheOption.OnLoad` 下按作用域释放图片流。复验桌面编译和自包含 Release 发布，固定源码指纹与 ZIP 哈希，随后走 M01、双图和章范围。 [编译定位](../src/QuizApp.Desktop/IntegratedPages.cs#L354)

### M1-02 · 阻断 · 创建会话出现无回执的正式档（M04、M08、M13）

`StartAsync` 先读目录回执，再按文件数分配序号并改名，最后写目录回执。隔离目录的 `receipts` 插入使用 `BEFORE INSERT` 故障注入后，创建报 SQLite 错误且正式档新增 1。移除故障并使用同一操作 ID 重试，正式档累计新增 2。已成功的同 ID 改用另一库仍返回原会话。进程内缺少会话创建队列，并发可能获得同一日期序号。最小修复是串行创建，把创建操作 ID 和请求关联持久化在会话内，在改名后可重建或查回回执，或实现能跨重启恢复的目录预留状态。复验改名前和改名后分别失败、相同请求并发、重启重放、同 ID 异请求和不同 ID 并发，核对正式文件数量及序号。 [创建链路](../src/QuizApp.Core/QuizApplication.cs#L82)

### M1-03 · 高 · 快速跳过、失败冲刷和切页存在草稿丢失路径（M06、M13）

当前「跳过」直接发 Skip，若用户填写后 650 ms 内点击，Core 只把已持久化的草稿随 Skip 保留。普通关闭与题内导航等待冲刷，但未检查冲刷成功就关闭或继续。更新遇到 `STALE_VERSION` 只提示错误，未按契约重读。核心故障注入还确认 SQLite 写入错误会抛出，现桌面命令处理没有统一捕获。最小修复是固定命令关联的会话与题目、串行冲刷及后续动作、写失败留在原页并保留输入、版本冲突重读后明确重试，并将存储异常转换为可处理错误。复验填写后立即跳过／换页／关闭、故障或版本失配时界面保留草稿，重开核对位置、版本和已提交结果。 [桌面动作](../src/QuizApp.Desktop/IntegratedPages.cs#L182) · [冲刷与回执](../src/QuizApp.Desktop/IntegratedPages.cs#L211) · [窗口关闭](../src/QuizApp.Desktop/MainWindow.xaml.cs#L42) · [Skip 持久化](../src/QuizApp.Core/QuizApplication.cs#L104)

### M1-04 · 阻断 · 异常档缺少明确状态，缺行时题目可错位（M13）

存档页把 `Corrupt` 与正常未结束轮都显示为「继续练习」，并提供整轮入本按钮。对另一份可打开的 SQLite 会话文件删除 `idx=0` 后，服务仍把它列为 `Finished`，题数从 6 变 5，读取第 0 题得到原第 1 题。代码读取 `body` 后按列表下标重建题序，未校验存档行号。最小修复是共用会话结构校验，检查必需表、元数据、连续题号、索引范围和冻结题数。兼容旧档时至少检查现存行号连续，给缺少历史预期题数的旧档保留读取路径。UI 显示「存档异常」并禁用续做和入本。复验非 SQLite 坏档、缺表、缺行、临时文件和好档共存，确认坏档留原件、好档能打开。 [会话加载](../src/QuizApp.Core/QuizApplication.cs#L57) · [扫描](../src/QuizApp.Core/QuizApplication.cs#L92) · [存档页](../src/QuizApp.Desktop/IntegratedPages.cs#L115)

### M1-05 · 阻断 · 已结束会话只能看到最后停留的题，快照验收入口不足（M08、M09）

Core 拒绝已结束轮的全部更新，包括 Navigate。桌面「查看结果」复用练习页，上一题和下一题仍发送 Navigate，历史页只显示参考答案，未显示该轮实际作答或简答已选得分点。「结束本轮」又只在已有反馈的题上出现，只跳过的轮次无处结束。16:47:10 已看到答案 JSON 和两类图片替换／移除入口。图片选择器还允许 GIF、BMP 和 WebP，Core 契约仅接受 PNG、JPEG，选中其他格式会在保存时报错。最小修复是用 `GetItemAsync` 做已结束轮只读翻题，显示 `Draft` 与 `Feedback.MetPointIds`，在进行中提供独立结束入口并等回执，将图像选择范围与 Core 对齐，并给出可定位的隔离题库修改步骤。复验 S2 末题跳过后结束，返回查看首题及两图，并比对现题与两轮历史的题干、答案、解析、图片和实际作答。 [Core 状态限制](../src/QuizApp.Core/QuizApplication.cs#L101) · [反馈](../src/QuizApp.Desktop/IntegratedPages.cs#L153) · [结束与翻题](../src/QuizApp.Desktop/IntegratedPages.cs#L179) · [编辑](../src/QuizApp.Desktop/IntegratedPages.cs#L72) · [图片契约](../src/QuizApp.Core/QuizApplication.cs#L38)

### M1-06 · 高 · 错题明细取到各次快照，界面只展示聚合卡片的标准答案（M10）

展开项显示来源及用户作答，题干与参考答案只从最新一条取值，各轮解析和图片也不可查看。同一题在两轮间修订后，就无法从明细核对各自版本。最小修复是按各明细 `Snapshot` 展示当轮题干、答案、解析及图片引用，为历史条目提供可取的独立图片数据，旧记录缺字段时显示明确占位。复验同题旧版答 A、新版答 C，展开后逐轮比对快照及作答内容，重复入本仍为 1 个条目 2 条明细。 [DTO](../src/QuizApp.Contracts/Models.cs#L51) · [明细 UI](../src/QuizApp.Desktop/IntegratedPages.cs#L253)

### M1-07 · 高 · 原生导入无效根对象可中断页面，落库后清理错误可伪装成失败（M02、M03）

隔离检查将有效 JSON 的 `bank` 设为 null，服务返回成功的不可提交预览且 `CandidateBank` 为空，桌面直接取 `Title`。另在批次暂存文件仍被打开时确认另存，调用抛出 IOException，但题库已完整提交，重试回执显示已提交。SQLite 目录事务保护题库和回执，失败契约在事务边界外破坏。最小修复是在预览前按必需结构返回有定位的验证错误，成功提交后先以持久回执返回，暂存清理失败留待重试。复验缺题库对象、缺答案、取消、提交回执写入失败、提交后清理失败和同批次重试。 [校验](../src/QuizApp.Core/QuizApplication.cs#L39) · [预览](../src/QuizApp.Core/QuizApplication.cs#L61) · [提交](../src/QuizApp.Core/QuizApplication.cs#L71) · [桌面预览](../src/QuizApp.Desktop/IntegratedPages.cs#L297)

### M1-08 · 高 · 切换题库后仍可把旧选中的根题保存到另一库（M09、题目身份）

编辑页切库只替换列表，列表清空选择时未清除 `_editingQuestion`。保存服务在目标库不存在该 ID 时忽略非空的期望版本并走新增。隔离探针把 B2 合法直属题携原版本发给 B1，返回成功，两库出现同一题目 ID。当前已有题目内容验证，能拒绝空题干及部分跨库无效章引用。最小修复是切库清空编辑状态，非空期望版本且目标不存在时拒绝写入，新增在同一事务检查全局 ID。复验带图章内题和无图直属题切库后立即点击保存，再检查两库题数、身份、修订号及星标聚合。 [页面选中状态](../src/QuizApp.Desktop/IntegratedPages.cs#L82) · [核心保存](../src/QuizApp.Core/QuizApplication.cs#L79)

### M1-09 · 阻断 · 目录库 v1 → v2 的恢复与前向版本保护（R16，当前构建已变更版本）

使用 RC1 包内程序集建 v1 数据，升级副本到 v2 后同一会话 ID、题序、当前位置、版本、错答、两图、星标和夜间主题均可读。旧错题行原本缺少新字段，重查补出了作答 A 和原轮名称。模拟较新版本 99 在 16:41:54 快照中被写回 2。16:43:20 构造器补丁移除了覆盖，复验仍为 99，且 `Settings.SaveAsync` 实测仍可写入。v1 → v2 未生成备份，逐条补数据及写版本号没有单一事务边界。核心写锁可拒绝同一根目录的第二写实例，WPF 启动时缺少友好提示。最小修复是任何业务写入前先读版本，对较新库采用明确只读模式或阻止写入并提示，对旧库先建立可恢复 SQLite 备份，在单事务迁移并以最后一步更新版本。复验真实 RC1 v1、回填中途失败、升级重试、未来版本打开及同数据根第二实例。 [迁移](../src/QuizApp.Core/QuizApplication.cs#L29) · [数据库连接和版本](../src/QuizApp.Core/QuizApplication.cs#L35) · [WPF 启动](../src/QuizApp.Desktop/MainWindow.xaml.cs#L25) · [契约](技术设计与开发交接.md#L49)

## 后续首版缺口

| 阶段与严重度 | 证据、影响、最小补齐与复验 |
| --- | --- |
| 目录维护 · 高 · R03–R05 | 当前公开接口只列树、查询、保存题目。组／库／嵌套章的完整管理、批量移动和同级排序无法走完。补齐单事务操作，移动保留题目 ID 和版本，复验非法目标回滚、重排序后新旧练习各自题序。 [目录接口](../src/QuizApp.Contracts/Models.cs#L57) |
| 原生冲突、Excel／CSV 与往返 · 高 · R06–R09 | 核心目前只接一份原生 JSON，预览确认按钮固定 `Create`，冲突无法在窗口中另存；导出已有原子文件替换，但缺按格式往返的交付证据。接入表格和冲突预览、确认以及预览修订，复验 UTF-8 BOM／GB18030、公式定位、两图字节哈希、章节树顺序与重复提交。 [导入入口](../src/QuizApp.Core/QuizApplication.cs#L61) · [导出](../src/QuizApp.Core/QuizApplication.cs#L80) · [预览确认](../src/QuizApp.Desktop/IntegratedPages.cs#L297) |
| 规则转换与 AI · 高 · R10–R13、R15 | Word／TXT／PDF 规则入口和本地解析未接入，设置当前只含主题。共享预览需带源定位；AI 首版按原契约实现默认关闭、仅在本次确认后发送和返回校验，密钥用当前 Windows 用户保护。复验本地断网转换、缺文字页、模拟响应与取消发送、错误和超时恢复。 [桌面入口状态](../src/QuizApp.Desktop/IntegratedPages.cs#L66) · [设置合同](../src/QuizApp.Contracts/Models.cs#L54) · [转换契约](技术设计与开发交接.md#L123) |
| 统计、分页和长期记录 · 高 · R14 | Core 有基础统计过滤，界面仅显示总览。练习星标查询即使传 1000，也被 Core 限为 500，错题页只按明细第一页聚合，存档页只取首 300。星标存档也只取收藏时的快照，缺现题优先与原库移除后的可靠取消。补齐筛选和续页或按 ID 查星标，按题分页再载明细，避免每次读取都为所有错题重开源会话；复验超过 500 条、分页边界、不同时间／题型、现题修订和原库移除后的状态。 [分页](../src/QuizApp.Core/QuizApplication.cs#L77) · [收藏](../src/QuizApp.Core/QuizApplication.cs#L113) · [统计](../src/QuizApp.Desktop/IntegratedPages.cs#L280) |
| 放量及发布升级 · 高 · R16 | 会话列表和读题每次扫描整轮 JSON，练习每次更新都会重写全轮题目与内嵌图片。修复阻断项后，按会话摘要、单题读写及存档版本演进做性能和恢复验证。复验大题库加图、不同日期多轮、迁移失败恢复和程序升级后数据路径。真实题库验证仍待实际样本和授权范围。 [存档读取](../src/QuizApp.Core/QuizApplication.cs#L57) · [会话写入](../src/QuizApp.Core/QuizApplication.cs#L108) · [验收矩阵](qa/acceptance-matrix.md#L74) |

关联依据：[技术设计与开发交接](技术设计与开发交接.md#L57) · [独立验收矩阵](qa/acceptance-matrix.md#L21)。复验应使用重新构建后的同一 ZIP 及新隔离数据根，将哈希、结果与各案所需证据一并留档。

