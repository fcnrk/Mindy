namespace Mindy.Cli;

/// <summary>One-shot exit codes (README "Exit codes").</summary>
public static class ExitCodes
{
    public const int Success = 0, Internal = 1, Usage = 2, Connection = 3, SatelliteError = 4, Unknown = 5, Interrupted = 130;
}
