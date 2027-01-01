using System.Windows.Forms;
using Microsoft.Win32;
using Treemap.Scanning;
using Xunit;

namespace Treemap.Host.WinForms.Tests;

/// <summary>The scan thread setting: default, saved value, and effect on the next scan.</summary>
public class ScanThreadsTests
{
    [Theory]
    [InlineData(null, 4)]
    [InlineData(1, 1)]
    [InlineData(0, 4)]
    [InlineData(99, 4)]
    public void TheBoxShowsTheSavedValueOrTheDefault(int? saved, int expected) => StaRunner.Run(() =>
    {
        using ScanShell shell = new(scanThreads: saved);

        Assert.Equal(ScanOptions.MaxParallelismHardLimit, shell.ScanThreadsBox.Items.Count);
        Assert.Equal(expected - 1, shell.ScanThreadsBox.SelectedIndex);
    });

    [Fact]
    public void ChoosingAValueSavesItAndTheNextScanUsesIt() => StaRunner.Run(() =>
    {
        List<int> saved = [];
        int used = 0;
        using ScanShell shell = new(
            (root, publisher, options, progress, token) =>
            {
                Volatile.Write(ref used, options.MaxParallelism);
                throw new OperationCanceledException();
            },
            saveScanThreads: saved.Add);
        _ = shell.Handle;
        Assert.Empty(saved);

        shell.ScanThreadsBox.SelectedIndex = 1;
        shell.StartScan(@"C:\data");
        Assert.False(shell.ScanThreadsBox.Enabled);
        StaRunner.PumpUntil(() => !shell.IsScanning);

        Assert.Equal([2], saved);
        Assert.Equal(2, Volatile.Read(ref used));
        Assert.True(shell.ScanThreadsBox.Enabled);
    });

    /// <summary>At 175% the text was cut off, because the box kept a fixed width.</summary>
    [Theory]
    [InlineData(9f)]
    [InlineData(16f)]
    public void TheBoxIsWideEnoughForItsText(float fontSize) => StaRunner.Run(() =>
    {
        using Font font = new("Segoe UI", fontSize);
        using ScanShell shell = new();
        _ = shell.Handle;
        shell.Font = font;

        ComboBox box = shell.ScanThreadsBox;
        int arrow = SystemInformation.GetVerticalScrollBarWidthForDpi(box.DeviceDpi);
        foreach (object item in box.Items)
        {
            int text = TextRenderer.MeasureText(item.ToString(), box.Font).Width;
            Assert.True(box.Width >= text + arrow, $"'{item}' needs {text + arrow}, the box is {box.Width} wide.");
        }
    });

    [Fact]
    public void TheSettingRoundTripsThroughTheRegistry()
    {
        string key = @"Software\Treemap.Tests-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.Null(ScanThreadsSetting.Load(key));
            ScanThreadsSetting.Save(2, key);
            Assert.Equal(2, ScanThreadsSetting.Load(key));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
    }
}
