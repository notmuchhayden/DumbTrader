using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DumbTrader.Services;

// One file per login/server/account, independent of the "remember login" setting.
internal sealed class AccountPasswordStore(string directory, string server, string username)
{
    internal string Server => server;

    private byte[] Key(string number) => SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{server}\0{username}\0{number.Trim().Replace("-", "", StringComparison.Ordinal)}"));

    private string FileName(byte[] key) => Path.Combine(directory, Convert.ToHexString(key) + ".bin");

    internal string? Load(string number)
    {
        var key = Key(number);
        try
        {
            var encrypted = File.ReadAllBytes(FileName(key));
            var bytes = ProtectedData.Unprotect(encrypted, key, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new XingQueryException("credential_error", "계좌 비밀번호를 읽지 못했습니다. 계좌 관리에서 다시 저장하세요.");
        }
    }

    internal void Save(string number, string? password)
    {
        var key = Key(number);
        var path = FileName(key);
        try
        {
            if (password is null)
            {
                File.Delete(path);
                return;
            }
            if (string.IsNullOrWhiteSpace(password) || password.Length > 8)
                throw new XingQueryException("credential_error", "계좌 비밀번호를 1~8자로 입력하세요.");

            Directory.CreateDirectory(directory);
            var bytes = Encoding.UTF8.GetBytes(password);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, ProtectedData.Protect(bytes, key, DataProtectionScope.CurrentUser));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                File.Delete(temp);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw new XingQueryException("credential_error", "저장된 계좌 비밀번호를 변경하지 못했습니다. 폴더 권한을 확인하세요.");
        }
    }
}
