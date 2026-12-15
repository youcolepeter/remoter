using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace RemoterClient3.Core;

public static class Util
{
    public static long NowMillis() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();

    public static byte[]? HexDecode(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length % 2 != 0)
        {
            return null;
        }
        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static bool ConstantTimeEquals(byte[] left, byte[] right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }
        var diff = 0;
        for (var index = 0; index < left.Length; index++)
        {
            diff |= left[index] ^ right[index];
        }
        return diff == 0;
    }

    public static bool ConstantTimeEquals(string left, string right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }
        var diff = 0;
        for (var index = 0; index < left.Length; index++)
        {
            diff |= left[index] ^ right[index];
        }
        return diff == 0;
    }

    public static string RandomToken() => Hex(RandomNumberGenerator.GetBytes(16));

    /// <summary>设置环境变量 REMOTER_CLIENT3_TRACE=1 后写入 %TEMP%\client3-trace.log。</summary>
    public static void Trace(string text)
    {
        if (Environment.GetEnvironmentVariable("REMOTER_CLIENT3_TRACE") == null)
        {
            return;
        }
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "client3-trace.log");
            File.AppendAllText(path, $"[{NowMillis()}] {text}{Environment.NewLine}");
        }
        catch
        {
            // 诊断日志失败不影响主流程
        }
    }

    public static void LogError(Exception error)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "client3-error.log");
            File.AppendAllText(
                path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {error}{Environment.NewLine}");
        }
        catch
        {
            // ignore
        }
        Debug.WriteLine(error);
    }

    public static string DisplayNumber(string number)
    {
        if (number.Length != 9)
        {
            return number;
        }
        return $"{number[..3]} {number[3..6]} {number[6..]}";
    }
}
