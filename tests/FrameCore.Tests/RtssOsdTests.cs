using System.IO.MemoryMappedFiles;
using System.Text;
using FrameCore.Overlay;

namespace FrameCore.Tests;

/// <summary>
/// The RTSS bridge against a simulated RTSS shared memory with the layout of RTSSSharedMemory.h (RTSS itself is not
/// needed – and never started – by these tests).
/// </summary>
public class RtssOsdTests
{
    private const int EntrySize = 256 + 256 + 4096;
    private const int Entries = 8;
    private const int ArrOffset = 4096;

    private sealed class FakeRtss : IDisposable
    {
        public readonly string Name = "FrameCoreTest.RTSS." + Guid.NewGuid().ToString("N");
        public readonly MemoryMappedFile File;
        public readonly MemoryMappedViewAccessor View;

        public FakeRtss(uint version = 0x00020015, uint signature = RtssOsdClient.Signature, uint entrySize = EntrySize)
        {
            File = MemoryMappedFile.CreateNew(Name, ArrOffset + EntrySize * Entries);
            View = File.CreateViewAccessor();
            View.Write(0, signature);
            View.Write(4, version);
            View.Write(20, entrySize);
            View.Write(24, (uint)ArrOffset);
            View.Write(28, (uint)Entries);
            View.Write(32, 0u);   // OSD frame
            View.Write(36, 0);    // busy
        }

        public long Entry(int i) => ArrOffset + (long)i * EntrySize;
        public string Read(long offset, int max)
        {
            var b = new byte[max];
            View.ReadArray(offset, b, 0, max);
            int n = Array.IndexOf(b, (byte)0);
            return Encoding.Latin1.GetString(b, 0, n < 0 ? max : n);
        }
        public void WriteString(long offset, string s)
        {
            var b = Encoding.ASCII.GetBytes(s + "\0");
            View.WriteArray(offset, b, 0, b.Length);
        }
        public string Owner(int i) => Read(Entry(i) + 256, 256);
        public string OsdEx(int i) => Read(Entry(i) + 512, 4096);
        public uint Frame => View.ReadUInt32(32);

        public void Dispose() { View.Dispose(); File.Dispose(); }
    }

    [Fact]
    public void Not_running_when_the_shared_memory_does_not_exist()
    {
        var c = new RtssOsdClient("FrameCoreTest.RTSS.missing." + Guid.NewGuid().ToString("N"));
        Assert.False(c.IsAvailable());
        Assert.Equal(RtssWriteResult.NotRunning, c.Write("x"));
        Assert.False(c.Release());
    }

    [Fact]
    public void Writes_text_into_the_first_free_slot_and_never_into_RTSS_own_slot_0()
    {
        using var rtss = new FakeRtss();
        rtss.WriteString(rtss.Entry(1) + 256, "SomeOtherTool");   // slot 1 belongs to another client
        var c = new RtssOsdClient(rtss.Name);

        Assert.True(c.IsAvailable());
        Assert.Equal(RtssWriteResult.Written, c.Write("FPS 144"));

        Assert.Equal("", rtss.Owner(0));
        Assert.Equal("SomeOtherTool", rtss.Owner(1));
        Assert.Equal(RtssOsdClient.OwnerName, rtss.Owner(2));
        Assert.Equal("FPS 144", rtss.OsdEx(2));
        Assert.Equal(1u, rtss.Frame);
        Assert.Equal(0, rtss.View.ReadInt32(36));   // lock released again
    }

    [Fact]
    public void Reuses_its_slot_on_later_writes_and_release_frees_only_its_own_slot()
    {
        using var rtss = new FakeRtss();
        var c = new RtssOsdClient(rtss.Name);
        c.Write("a");
        c.Write("b – Ø 60 °C");
        Assert.Equal(RtssOsdClient.OwnerName, rtss.Owner(1));
        Assert.Equal("", rtss.Owner(2));
        Assert.Equal("b - Ø 60 °C", rtss.OsdEx(1));   // RTSS reads 8-bit text: the en dash becomes a hyphen

        rtss.WriteString(rtss.Entry(3) + 256, "SomeOtherTool");
        Assert.True(c.Release());
        Assert.Equal("", rtss.Owner(1));
        Assert.Equal("", rtss.OsdEx(1));
        Assert.Equal("SomeOtherTool", rtss.Owner(3));
        Assert.False(c.Release());   // nothing left to release
    }

    [Fact]
    public void Release_cleans_up_a_slot_left_by_a_crashed_instance()
    {
        using var rtss = new FakeRtss();
        new RtssOsdClient(rtss.Name).Write("stale");
        // a new process (new client object) finds the slot by its owner tag
        Assert.True(new RtssOsdClient(rtss.Name).Release());
        Assert.Equal("", rtss.Owner(1));
    }

    [Fact]
    public void Busy_lock_held_by_someone_else_skips_the_write()
    {
        using var rtss = new FakeRtss();
        rtss.View.Write(36, 1);
        var c = new RtssOsdClient(rtss.Name);
        Assert.Equal(RtssWriteResult.Busy, c.Write("x"));
        Assert.Equal("", rtss.Owner(1));
        Assert.Equal(1, rtss.View.ReadInt32(36));   // the other holder's lock is untouched
    }

    [Fact]
    public void Old_RTSS_without_extended_text_uses_the_256_char_field()
    {
        using var rtss = new FakeRtss(version: 0x00020005, entrySize: 512);
        var c = new RtssOsdClient(rtss.Name);
        Assert.Equal(RtssWriteResult.Written, c.Write(new string('x', 400)));
        Assert.Equal(255, rtss.Read(4096 + 512, 256).Length);   // slot 1 with the 512-byte entry stride
    }

    [Theory]
    [InlineData(0x12345678u, 0x00020015u, (uint)EntrySize)]   // wrong signature
    [InlineData(RtssOsdClient.Signature, 0x00010000u, (uint)EntrySize)]   // too old
    [InlineData(RtssOsdClient.Signature, 0x00020015u, 100u)]   // entry too small for the fields used
    public void Unknown_layouts_are_left_alone(uint signature, uint version, uint entrySize)
    {
        using var rtss = new FakeRtss(version, signature, entrySize);
        var c = new RtssOsdClient(rtss.Name);
        Assert.False(c.IsAvailable());
        Assert.Equal(RtssWriteResult.Unsupported, c.Write("x"));
        Assert.Equal("", rtss.Owner(1));
    }

    [Fact]
    public void Formatter_uses_the_overlay_settings_metrics_and_colours()
    {
        var s = new OverlaySettings
        {
            AccentColor = "#00FF00", TextColor = "#FFFFFF",
            Metrics = new() { OverlayMetric.Fps, OverlayMetric.OnePercentLow, OverlayMetric.FrameTimeGraph, OverlayMetric.GpuTemperature, OverlayMetric.BoostStatus }
        };
        string text = RtssOsdFormatter.Format(OverlayData.Sample, s);
        string[] lines = text.Split('\n');
        Assert.Equal("<C=00FF00>47 FRAMECORE<C>", lines[0]);
        Assert.Equal("FPS <C=FFFFFF>144<C>", lines[1]);
        Assert.Equal("1 % Low <C=FFFFFF>101 FPS<C>", lines[2]);
        Assert.Equal("GPU-Temp. <C=FFFFFF>67 °C<C>", lines[3]);       // graph is skipped in the text OSD
        Assert.Equal("Boost <C=00FF00>aktiv<C>", lines[4]);
        Assert.Equal(5, lines.Length);
        Assert.All(RtssOsdClient.Encode(text), b => Assert.NotEqual((byte)'?', b));
    }

    [Fact]
    public void Formatter_horizontal_layout_missing_values_and_stale_marker()
    {
        var s = new OverlaySettings { Orientation = OverlayOrientation.Horizontal, Metrics = new() { OverlayMetric.Fps, OverlayMetric.CpuTemperature } };
        string text = RtssOsdFormatter.Format(OverlayData.Empty with { IsStale = true }, s);
        Assert.DoesNotContain("\n", text);
        Assert.Contains("(veraltet)", text);
        Assert.Contains("CPU-Temp. <C=F4F4F5>-<C>", text);   // no value, no unit, never estimated
    }

    [Fact]
    public void Rtss_output_is_opt_in()
    {
        Assert.False(new OverlaySettings().UseRtss);
        var s = System.Text.Json.JsonSerializer.Deserialize<OverlaySettings>("{\"UseRtss\":true}")!;
        Assert.True(s.Sanitize().Clone().UseRtss);
    }
}
