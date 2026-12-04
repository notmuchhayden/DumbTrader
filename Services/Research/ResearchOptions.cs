using System.IO;
using System.Security.Cryptography;

namespace DumbTrader.Services;

internal sealed record ResearchOptions(
    bool Collect = false, bool Analyze = false, string EcosKey = "", string DartKey = "", string FredKey = "",
    int KoreaBriefingHour = 8, int DailyAnalysisCalls = 12, string? Model = null, string? Effort = null,
    bool IncludeExternalEvidence = false, bool AutomatePaper = false, bool BrokerQueries = false)
{
    internal string KeyFor(string source) => source switch { "ECOS" => EcosKey, "DART" => DartKey, "FRED" => FredKey, _ => "" };

    internal void Validate()
    {
        if (KoreaBriefingHour is < 0 or > 23 || DailyAnalysisCalls is < 1 or > 1000 ||
            !Key(EcosKey, 16, 100) || !Key(DartKey, 40, 40) || !Key(FredKey, 32, 32) ||
            Model?.Length > 100 || (Effort is not (null or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" or "ultra")))
            throw new ArgumentException("AI 운용 시간, 일일 호출 수, API 키 또는 모델 설정을 확인하세요.");
    }

    private static bool Key(string value, int min, int max) => value.Length == 0 ||
        (value.Length >= min && value.Length <= max && value.All(char.IsAsciiLetterOrDigit));
}

internal sealed class ResearchOptionsStore(string path)
{
    private readonly object _gate = new();
    private ResearchOptions? _cached;
    internal event Action<ResearchOptions>? Changed;

    internal ResearchOptions Load()
    {
        lock (_gate)
        {
            if (_cached is not null) return _cached;
            if (!File.Exists(path)) return _cached = new();
            var plaintext = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                var value = ResearchJson.Read<ResearchOptions>(System.Text.Encoding.UTF8.GetString(plaintext));
                value.Validate();
                return _cached = value;
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
    }

    internal void Save(ResearchOptions options)
    {
        options.Validate();
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var plaintext = System.Text.Encoding.UTF8.GetBytes(ResearchJson.Write(options));
            try
            {
                File.WriteAllBytes(temporary, ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser));
                File.Move(temporary, path, overwrite: true);
                _cached = options;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        Changed?.Invoke(options);
    }
}
