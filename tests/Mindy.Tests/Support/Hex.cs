namespace Mindy.Tests.Support;

internal static class HexUtil
{
    public static byte[] Hex(string s) => Convert.FromHexString(s.Replace(" ", ""));
}
