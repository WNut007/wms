namespace WMS.BLL.Services.Oms.Platforms;

// Encrypts app secrets and shop tokens before they reach the database. The Web
// layer implements it with ASP.NET Core Data Protection; keys live outside the
// database so a DB copy alone cannot be used against a platform.
public interface ISecretProtector
{
    byte[] Protect(string plaintext);
    string Unprotect(byte[] ciphertext);
}

// Hands out the HttpClient platform adapters send with (IHttpClientFactory in Web).
public interface IPlatformHttpClientProvider
{
    HttpClient Get();
}
