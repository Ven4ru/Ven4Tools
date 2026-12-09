using System.Security.Cryptography;
using System.Text;

// Подпись списка контрольных сумм выпуска Linux (SHA256SUMS → SHA256SUMS.sig).
// Ключ — тот же, что у манифеста обновлений лаунчера (update-manifest-signing-*.pem),
// но префикс домена свой: подпись version.json не примется за подпись выпуска Linux и наоборот.
// Проверяет подпись клиент Linux (linux/Ven4Tools.Linux/Services/LinuxReleaseLogic.cs).
//
//   sign   <SHA256SUMS> <приватный ключ PEM>   → пишет SHA256SUMS.sig рядом
//   verify <SHA256SUMS> <SHA256SUMS.sig> <публичный ключ PEM>
const string DomainSeparator = "Ven4Tools.LinuxRelease.v1\n";

static byte[] Payload(string sumsPath) =>
    Encoding.UTF8.GetBytes(DomainSeparator).Concat(File.ReadAllBytes(sumsPath)).ToArray();

if (args.Length == 3 && args[0] == "sign")
{
    var sums = Path.GetFullPath(args[1]);
    using var key = ECDsa.Create();
    key.ImportFromPem(File.ReadAllText(args[2]));
    var signature = Convert.ToBase64String(key.SignData(Payload(sums), HashAlgorithmName.SHA256));
    var sigPath = sums + ".sig";
    File.WriteAllText(sigPath, signature + "\n", new UTF8Encoding(false));
    Console.WriteLine(sigPath);
    return 0;
}

if (args.Length == 4 && args[0] == "verify")
{
    using var key = ECDsa.Create();
    key.ImportFromPem(File.ReadAllText(args[3]));
    bool valid;
    try
    {
        valid = key.VerifyData(Payload(Path.GetFullPath(args[1])),
            Convert.FromBase64String(File.ReadAllText(args[2]).Trim()), HashAlgorithmName.SHA256);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Ошибка проверки подписи: {ex.GetType().Name}: {ex.Message}");
        valid = false;
    }
    if (!valid)
    {
        Console.Error.WriteLine($"НЕВАЛИДНО: {args[2]} не соответствует {args[1]}");
        return 1;
    }
    Console.WriteLine("OK: подпись соответствует SHA256SUMS");
    return 0;
}

Console.Error.WriteLine("Использование: sign <SHA256SUMS> <private.pem> | verify <SHA256SUMS> <SHA256SUMS.sig> <public.pem>");
return 2;
