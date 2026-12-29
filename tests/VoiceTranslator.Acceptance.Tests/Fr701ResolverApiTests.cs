using System.Reflection;
using VoiceTranslator.Acceptance.Tests.Infrastructure;
using VoiceTranslator.Core.Diagnostics;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// E-7（§10.7）：`LogDirectoryResolver.FindExistingDirectory` 的冻结 API 用例 A～F。
/// 只做存在性判断：不建目录、不做写探测、参数校验与 Resolve 一致。
/// 方法尚未实现时用反射报「未实现（E-7/W4）」，不让整个测试项目编译失败。
/// </summary>
public sealed class Fr701ResolverApiTests
{
    private const string MethodName = "FindExistingDirectory";

    [Fact]
    [Trait("contract", "E-7")]
    public void E7_A_两个目录都不存在时返回_null_且不创建目录()
    {
        using var workspace = new TempWorkspace();
        var baseDirectory = Path.Combine(workspace.Directory, "app");
        var fallback = Path.Combine(workspace.Directory, "fallback");
        var primary = Path.Combine(baseDirectory, LogDirectoryResolver.FolderName);

        var result = Invoke(baseDirectory, fallback);

        Assert.Null(result);
        Assert.False(Directory.Exists(primary), "E-7 用例 A：不得创建 primary");
        Assert.False(Directory.Exists(fallback), "E-7 用例 A：不得创建 fallback");
    }

    [Fact]
    [Trait("contract", "E-7")]
    public void E7_B_仅_primary_存在时返回_primary()
    {
        using var workspace = new TempWorkspace();
        var baseDirectory = Path.Combine(workspace.Directory, "app");
        var fallback = Path.Combine(workspace.Directory, "fallback");
        var primary = Path.Combine(baseDirectory, LogDirectoryResolver.FolderName);
        Directory.CreateDirectory(primary);

        var result = Invoke(baseDirectory, fallback);

        Assert.Equal(Path.GetFullPath(primary), Path.GetFullPath(result!));
        Assert.False(Directory.Exists(fallback));
    }

    [Fact]
    [Trait("contract", "E-7")]
    public void E7_C_仅_fallback_存在时返回_fallback()
    {
        using var workspace = new TempWorkspace();
        var baseDirectory = Path.Combine(workspace.Directory, "app");
        var fallback = Path.Combine(workspace.Directory, "fallback");
        var primary = Path.Combine(baseDirectory, LogDirectoryResolver.FolderName);
        Directory.CreateDirectory(fallback);

        var result = Invoke(baseDirectory, fallback);

        Assert.Equal(Path.GetFullPath(fallback), Path.GetFullPath(result!));
        Assert.False(Directory.Exists(primary));
    }

    [Fact]
    [Trait("contract", "E-7")]
    public void E7_D_两者都存在时返回_primary_顺序与_Resolve_一致()
    {
        using var workspace = new TempWorkspace();
        var baseDirectory = Path.Combine(workspace.Directory, "app");
        var fallback = Path.Combine(workspace.Directory, "fallback");
        var primary = Path.Combine(baseDirectory, LogDirectoryResolver.FolderName);
        Directory.CreateDirectory(primary);
        Directory.CreateDirectory(fallback);

        var result = Invoke(baseDirectory, fallback);

        Assert.Equal(Path.GetFullPath(primary), Path.GetFullPath(result!));
    }

    [Theory]
    [Trait("contract", "E-7")]
    [InlineData(null, "fallback")]
    [InlineData("", "fallback")]
    [InlineData("  ", "fallback")]
    [InlineData("base", null)]
    [InlineData("base", "")]
    [InlineData("base", "  ")]
    public void E7_E_任一参数为空时抛_ArgumentException(string? baseDirectory, string? fallbackDirectory)
    {
        FindMethod(); // 未实现时先给出「E-7/W4 未实现」的明确失败信息，而不是抛异常类型不匹配。
        Assert.ThrowsAny<ArgumentException>(() => Invoke(baseDirectory, fallbackDirectory));
    }

    [Fact]
    [Trait("contract", "E-7")]
    public void E7_F_与_Resolve_返回的已存在目录一致()
    {
        using var workspace = new TempWorkspace();
        var baseDirectory = Path.Combine(workspace.Directory, "app");
        var fallback = Path.Combine(workspace.Directory, "fallback");
        Directory.CreateDirectory(fallback);

        var resolved = LogDirectoryResolver.Resolve(baseDirectory, fallback, Directory.Exists);
        var found = Invoke(baseDirectory, fallback);

        Assert.NotNull(resolved.Directory);
        Assert.Equal(Path.GetFullPath(found!), Path.GetFullPath(resolved.Directory!));
    }

    private static string? Invoke(string? baseDirectory, string? fallbackDirectory)
    {
        try
        {
            return (string?)FindMethod().Invoke(null, new object?[] { baseDirectory, fallbackDirectory });
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw exception.InnerException;
        }
    }

    private static MethodInfo FindMethod()
    {
        var method = typeof(LogDirectoryResolver).GetMethod(
            MethodName,
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: new[] { typeof(string), typeof(string) },
            modifiers: null);

        if (method is null)
        {
            Assert.Fail(
                "F701-3/4 未实现（E-7/W4）：LogDirectoryResolver.FindExistingDirectory(string,string) 不存在。"
                + "这是功能缺失，不是测试缺陷；§10.7 已冻结签名与「只读不建目录」语义。");
            throw new InvalidOperationException("FindExistingDirectory 未实现");
        }

        return method;
    }
}
