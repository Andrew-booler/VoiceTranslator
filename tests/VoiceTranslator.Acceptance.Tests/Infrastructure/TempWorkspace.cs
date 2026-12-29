using System.Text;

namespace VoiceTranslator.Acceptance.Tests.Infrastructure;

/// <summary>每个用例独立临时目录；不写仓库、不共享状态。</summary>
internal sealed class TempWorkspace : IDisposable
{
    public string Directory { get; } =
        Path.Combine(Path.GetTempPath(), "vt-acceptance-" + Guid.NewGuid().ToString("N"));

    public TempWorkspace() => System.IO.Directory.CreateDirectory(Directory);

    public string Write(string fileName, string content, bool bom = false, bool crlf = false)
    {
        var text = crlf ? content.Replace("\n", "\r\n", StringComparison.Ordinal) : content;
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: bom);
        var path = Path.Combine(Directory, fileName);
        File.WriteAllText(path, text, encoding);
        return path;
    }

    public string WriteBytes(string fileName, byte[] bytes)
    {
        var path = Path.Combine(Directory, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响验收结论。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
