using System.Text;
using RemoteSwitcher.Agent.Helper;
using RemoteSwitcher.Protocol.Files;

namespace RemoteSwitcher.Live.Tests;

public class UserClipboardReaderTests
{
    [Fact]
    public void ParsesCopiedFiles()
    {
        string output = "F\n" + @"C:\rstest\a_small.txt" + "\r\n" + @"D:\사진\여름 휴가.jpg" + "\n";
        var content = UserClipboardReader.Parse(output);
        Assert.NotNull(content);
        Assert.Null(content!.Text);
        Assert.Equal(new[] { @"C:\rstest\a_small.txt", @"D:\사진\여름 휴가.jpg" }, content.Files);
    }

    [Fact]
    public void ParsesText_AsBase64SoLineBreaksSurvive()
    {
        string text = "첫 줄\r\nsecond line\n";
        var content = UserClipboardReader.Parse("T\n" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
        Assert.Equal(text, content?.Text);
        Assert.Null(content?.Files);
    }

    [Fact]
    public void ParsesAnImage_AsBase64Png()
    {
        byte[] png = { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var content = UserClipboardReader.Parse("I\n" + Convert.ToBase64String(png));
        Assert.Equal(png, content?.Image);
        Assert.Null(content?.Text);
        Assert.Null(content?.Files);
    }

    [Theory]
    [InlineData("I\n")]
    [InlineData("I\n%%%")]
    [InlineData("R\n%%%")]
    public void BrokenImage_IsNull(string output) => Assert.Null(UserClipboardReader.Parse(output));

    [Fact]
    public void ParsesARefusedImage_WithItsReason()
    {
        string reason = "이미지가 너무 큽니다 (8000 x 5100).";
        var content = UserClipboardReader.Parse("R\n" + Convert.ToBase64String(Encoding.UTF8.GetBytes(reason)));
        Assert.Equal(reason, content?.Refused);
        Assert.Null(content?.Image);
        Assert.Null(content?.Text);
        Assert.Null(content?.Files);
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new System.Drawing.Bitmap(width, height);
        using var stream = new MemoryStream();
        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
        return stream.ToArray();
    }

    [Fact]
    public void PngOnly_TakesTheAppsOwnPng_AndLeavesABitmapToTheCaller()
    {
        byte[] png = Png(3, 2);
        byte[] dib = ClipboardImages.PngToDib(png);
        var both = new Dictionary<string, object> { [ClipboardImages.PngFormat] = new MemoryStream(png), [ClipboardImages.DibFormat] = new MemoryStream(dib) };
        var dibOnly = new Dictionary<string, object> { [ClipboardImages.DibFormat] = new MemoryStream(dib) };

        Assert.Equal(png, UserClipboardReader.ReadImage(f => both.GetValueOrDefault(f), pngOnly: true).Png);
        Assert.Equal((null, null), UserClipboardReader.ReadImage(f => dibOnly.GetValueOrDefault(f), pngOnly: true));
        // Without the limit (the helper saw no image at all), a bitmap is converted here
        Assert.NotNull(UserClipboardReader.ReadImage(f => dibOnly.GetValueOrDefault(f), pngOnly: false).Png);
    }

    [Fact]
    public void ImageTooLarge_IsRefused_WithTheReason()
    {
        byte[] png = Png(2, 2);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), 8000);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), 5100);

        var (image, refused) = UserClipboardReader.ReadImage(f => f == ClipboardImages.PngFormat ? new MemoryStream(png) : null, pngOnly: true);

        Assert.Null(image);
        Assert.Contains("8000 x 5100", refused);
    }

    private sealed class Sent
    {
        public readonly List<string> Calls = new();
        public int RawReads;
        public UserClipboardReader.Handlers Handlers => new(
            files => Calls.Add($"files {files.Count}"),
            text => Calls.Add($"text {text}"),
            (data, isPng) => Calls.Add($"image {data.Length} png={isPng}"),
            reason => Calls.Add($"refused {reason}"));
    }

    [Fact]
    public void ReaderFoundNothing_TheHelpersOwnBitmapIsSent()
    {
        var sent = new Sent();
        UserClipboardReader.Deliver(null, () => { sent.RawReads++; return (new byte[7], false); }, sent.Handlers);
        Assert.Equal(new[] { "image 7 png=False" }, sent.Calls);
    }

    [Fact]
    public void AppsOwnPng_IsSent_InsteadOfTheBitmap()
    {
        var sent = new Sent();
        UserClipboardReader.Deliver(new UserClipboardReader.Content(null, null, new byte[5]), () => { sent.RawReads++; return (new byte[7], false); }, sent.Handlers);
        Assert.Equal(new[] { "image 5 png=True" }, sent.Calls);
        Assert.Equal(0, sent.RawReads);
    }

    [Fact]
    public void RefusedImage_IsReportedOnce_AndNotSentAnotherWay()
    {
        var sent = new Sent();
        UserClipboardReader.Deliver(new UserClipboardReader.Content(null, null, Refused: "too large"), () => { sent.RawReads++; return (new byte[7], false); }, sent.Handlers);
        Assert.Equal(new[] { "refused too large" }, sent.Calls);
        Assert.Equal(0, sent.RawReads);
    }

    [Fact]
    public void Text_Wins_AndNothingElseIsRead()
    {
        var sent = new Sent();
        UserClipboardReader.Deliver(new UserClipboardReader.Content(null, "a\tb"), () => { sent.RawReads++; return (new byte[7], false); }, sent.Handlers);
        Assert.Equal(new[] { "text a\tb" }, sent.Calls);
        Assert.Equal(0, sent.RawReads);
    }

    [Fact]
    public void NothingAnywhere_SendsNothing()
    {
        var sent = new Sent();
        UserClipboardReader.Deliver(null, null, sent.Handlers);
        UserClipboardReader.Deliver(null, () => null, sent.Handlers);
        Assert.Empty(sent.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("F\n")]
    [InlineData("T\nnot base64!")]
    [InlineData("garbage")]
    public void NothingUsable_IsNull(string output) => Assert.Null(UserClipboardReader.Parse(output));
}
