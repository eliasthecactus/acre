using Microsoft.AspNetCore.DataProtection;

namespace Acre.Infrastructure;

public sealed class SecretBox(IDataProtectionProvider provider)
{
    private readonly IDataProtector protector = provider.CreateProtector("Acre.EncryptedSecrets.v1");
    public string Protect(string value) => protector.Protect(value);
    public string Unprotect(string value) => protector.Unprotect(value);
}
