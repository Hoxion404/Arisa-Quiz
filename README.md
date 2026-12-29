# Arisa Quiz

简体中文 · [English](README.en.md)

Arisa Quiz 是一款 Windows 离线刷题应用。你可以导入自己的题库，按章节练习，随时从存档继续。题库和练习记录都保存在本机。

## [下载 Windows x64 版](https://github.com/Hoxion404/Arisa-Quiz/releases/download/v1-rc25-title/Arisa-Quiz-v1-rc25-title-win-x64.zip)

RC25 · ZIP 压缩包，74.9 MiB · [版本说明](https://github.com/Hoxion404/Arisa-Quiz/releases/tag/v1-rc25-title)

右键点击下载的 ZIP，选择「全部解压」。打开解压后的文件夹，双击 **`QuizApp.exe`** 即可启动。请保留同目录的其他文件，软件已包含 .NET 桌面运行时。

## 第一次练习

1. 将 `samples` 文件夹里的 `五种题型合成样本.quizbank.json` 拖入窗口，或点击「导入题库」选择文件。
2. 在预览中核对题目和答案，点击「确认导入」。
3. 选择要练习的章节，按题库顺序或随机出题，点击「开始练习」。

示例包含单选、多选、不定项、填空和简答五种题型。简答题可对照参考答案和得分点自评。

## 复习错题

答题时可以将单题加入错题本。练习结束后，也可以打开对应的存档，点击「整轮错题入本」，一次收录本轮的所有错题。

答对了但还想复习的题目，可以加星标，之后在星标列表中集中查看。

## 制作题库

已有题目和答案时，可以参考[题库格式与转换指南](docs/题库格式规则与外部AI转换.md)手动整理，也可以将指南和原题一起交给外部 AI 转换。将生成的 JSON 单独保存为 UTF-8 编码的 `.quizbank.json` 文件，导入时核对答案。

## 从源码运行

在 Windows x64 上安装 .NET 10 SDK（版本见 [global.json](global.json)），然后在仓库根目录运行以下命令。

```powershell
dotnet run --project src/QuizApp.Desktop/QuizApp.Desktop.csproj
```
