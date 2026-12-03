using System.Text;
using OpenDeepWiki.Services.Repositories;
using Xunit;

namespace OpenDeepWiki.Tests.Services.Repositories;

public class ScanPageTitleTests
{
    private static string Name(string markdown, params string[] others) =>
        ScanPageTitle.Create(markdown, "磁盘恢复", ["disk/LvmReader.cpp"], "scan-abcdef/1", others);

    [Fact]
    public void UsesTheSpecificHeadingWithoutMarkdownOrFileSystemDelimiters()
    {
        Assert.Equal("BitLocker：TPM／PIN 验证", Name("# **BitLocker**:`TPM/PIN` [验证](src/device.h) ##"));
        Assert.Equal("LVM 卷组恢复", Name("# LVM 卷组恢复\n\n## 设备接口"));
    }

    [Fact]
    public void GenericTitlesAndCodeSamplesGiveWayToTheActualTopic()
    {
        Assert.Equal("LVM 快照挂载", Name("""
            # 磁盘恢复 · 3
            ## 模块概述
            ```sh
            # this is a comment
            ```
            ## 1. LVM 快照挂载
            """));
        Assert.Equal("LvmReader.cpp", Name("An untitled paragraph.\n\n### Source evidence"));
    }

    [Fact]
    public void SkipsCommonOutlinesAndPrefersSpecificTerminology()
    {
        Assert.Equal("BitLocker 密钥验证与设备解锁", Name("""
            # 磁盘恢复（第 2 批）
            ## 1. 范围与证据边界
            ## 2. 主要数据结构
            ## 3. BitLocker 密钥验证与设备解锁
            """));
        Assert.Equal("碎片文件重组", Name("# 磁盘恢复\n## 概览与职责\n## 模块职责与边界\n## 碎片文件重组"));
    }

    [Fact]
    public void QualifiesRepeatedHeadingsWithTopicsThenSourceNames()
    {
        const string body = "# LVM\n## 快照恢复";
        Assert.Equal("LVM · 快照恢复", Name(body, "lvm"));
        Assert.Equal("LVM · LvmReader.cpp", Name(body, "lvm", "LVM · 快照恢复"));
        var used = new[] { "lvm", "LVM · 快照恢复", "LVM · LvmReader.cpp", "LVM · disk／LvmReader.cpp" };
        var lastResort = Name(body, used);
        Assert.DoesNotContain(lastResort, used);
        Assert.Equal(lastResort, Name(body, used));
    }

    [Fact]
    public void NamesArePortableEvenForReservedDevicesAndLongUnicodeHeadings()
    {
        Assert.Equal("_CON", Name("# CON."));
        var title = Name("# 卷" + string.Concat(Enumerable.Repeat("🙂", 100)));
        Assert.True(Encoding.UTF8.GetByteCount(title + ".md") <= 255);
        Assert.Equal(title, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(title)));
        Assert.NotEqual(title, Name("# " + title, title));
    }

    [Fact]
    public void NewModuleFoldersHavePortableNamesAndUseTheirRootToDisambiguate()
    {
        var module = new ScanModule("src/fs", "磁盘:恢复", [], [], [], [], []);
        Assert.Equal("磁盘：恢复 · src／fs", ScanPageTitle.ForModule(module, ["磁盘：恢复"]));
        Assert.Equal("Root", ScanPageTitle.ForModule(module with { Title = "", Root = "." }, []));
    }
}
