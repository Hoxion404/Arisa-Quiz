# M1 RC2 技术评审

评审结论：RC2 暂不建议签收。D03 仍有输入丢失窗口，原生 JSON 的错误预览有未处理异常路径。以下结论对应 2026-12-08 22:11 的 Windows x64 构建，ZIP SHA-256 为 `E90A0E187AD45FEBE7779193F28059B334C4CDE998D2323CE94B446B402D381F`。

## 影响 M1 签收

- **D03 / M06 · 待修复，代码审读。** 在未提交的填空或简答输入 A，点击「下一题」或切换左栏页面。让写入暂缓，在旧输入框仍可编辑时把 A 改为 B，再让页面在 B 的 650 毫秒防抖到期前完成切换。`FlushDraftAsync` 在等待写入前已取到 A，切页仍允许输入，B 的定时保存到期后因页面或题目已变而跳过。回原题只会恢复 A。切换主题会重建同题控件，也可能让防抖读回 A。普通关窗路径会先禁用输入、等待练习操作和草稿写入，延迟二次关闭，并在 `Closed` 释放服务。独立 GUI 仍需覆盖立即关窗、在途写入、保存失败后留在原题。 [切页与关窗](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Desktop/MainWindow.xaml.cs#L65) · [防抖与翻题](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Desktop/IntegratedPages.cs#L500)

- **错误预览 / M02–M03 · 待修复，代码审读与 .NET 表达式核验。** 把合成原生文件中有效填空题的一个 `answer.blanks` 条目的 `accepted` 改为 `null`，再从「导入题库」打开。核心会正确生成校验错误并禁止确认，WPF 仍格式化该题答案，将 `null` 交给 `string.Join`，使预览在打开前抛出 `ArgumentNullException`。实测的是该 .NET 重载，整包窗口由独立验收复测。 [核心校验](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Core/QuizApplication.cs#L64) · [预览回显](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Desktop/IntegratedPages.cs#L752) · [格式化](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Desktop/IntegratedPages.cs#L808)

## 复验与后续

- **D07 / M08–M11 · 代码路径符合预期，待独立 GUI。** 已结束存档的「上一题／下一题」按索引调用 `GetItemAsync` 并只更新内存中的显示位置。历史页没有提交、跳过和自评入口。星标按题目 ID 写目录库，单题入本只对错题展示，错题明细以轮次和题目 ID 去重。复验混合状态来回翻题、旧题快照及图片，操作星标和入本后比对原存档位置、版本和判定。 [回看与入口](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Desktop/IntegratedPages.cs#L344) · [读取与错题记录](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Core/QuizApplication.cs#L141)

- **预览状态 / M02 · 待修复，代码审读。** 打开一个有效预览后点标题栏 ×，目录不会入库，未确认的文件仍留在 `staging`。点击「取消」时若该文件被占用，核心返回清理失败，界面依旧关窗。点「确认导入」后窗口仍接受「取消」或 ×，在途提交可以先完成而入库。需要让窗口关闭和取消共用清理，并在确认在途期间给出一致的交互结果。 [预览事件](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Desktop/IntegratedPages.cs#L737) · [取消和提交](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Core/QuizApplication.cs#L93)

- **R12 · 首版 GUI 核对仍有缺项，代码审读。** 固定包的 Core 探针记录了两章两题、父子关系、C 与 A+D、确认前后及重启持久化。预览已增加「校验通过」和参考答案，合成样本的预览界面只显示章节总数，无法核对 `Message records → Review` 的父子关系及两题归属。剪贴板和 GUI 路径待独立验收。 [预览](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Desktop/IntegratedPages.cs#L745) · [验收矩阵](../qa/acceptance-matrix.md#L70)

- **R16 · 目录库保护已落代码，待固定包升级复验。** v1 先生成 SQLite 备份，在单事务回填并最后写版本 2。未来版本在业务写入前拒绝打开，释放目录写锁，WPF 显示版本提示。构建记录汇总为核心测试 7/7 通过。仍需用实际 RC1 v1 副本核对备份可恢复、旧轮次身份、题序与图片，以及未来目录和同根第二实例的桌面提示。可按测试的旧表缺列场景复验失败：回滚后版本保留为 1，但启动窗口未捕获该路径抛出的 `SqliteException`，没有可恢复的迁移失败提示。 [目录库打开与迁移](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Core/QuizApplication.cs#L29) · [启动错误处理](../../tmp/m1-rc2-publish-20261208-221107-199/source/src/QuizApp.Desktop/MainWindow.xaml.cs#L31)

亲核 ZIP、包内 Core DLL 和 15 个源码文件的 SHA-256，并核验上述 .NET 重载。核心测试与 R12 Core 探针结果取自 22:14 构建记录。本次未启动应用或重跑记录中的测试。 [构建记录](../qa/evidence/m1-rc2-build/integration-checks.txt) · [源码指纹](../qa/evidence/m1-rc2-build/source-sha256.txt)
