using System.Globalization;
using StudyLock.Core.Models;
using StudyLock.Core.Security;

// ============================================================================
// 紧急出口签名工具：给搭子（或未来的自己）用，不装在本机。
// 流程：被锁的人把界面上的挑战码发给搭子 → 搭子运行 sign 生成签名 →
//       被锁的人把签名贴回界面 → 服务端用登记过的公钥验签。
// ============================================================================

var parsed = Options.Parse(args);
if (parsed.IsHelp || parsed.Command.Length == 0)
{
    PrintHelp();
    return parsed.Command.Length == 0 && !parsed.IsHelp ? 2 : 0;
}

try
{
    switch (parsed.Command.ToLowerInvariant())
    {
        case "keygen":
            return Keygen(parsed);
        case "sign":
            return Sign(parsed);
        case "verify":
            return Verify(parsed);
        case "confirm":
            return Confirm(parsed);
        case "unlock-response":
            return UnlockResponse(parsed);
        default:
            Console.Error.WriteLine($"未知命令：{parsed.Command}");
            PrintHelp();
            return 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("失败：" + ex.Message);
    return 1;
}

static int Keygen(Options parsed)
{
    var output = parsed.Get("--out") ?? Directory.GetCurrentDirectory();
    Directory.CreateDirectory(output);

    var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
    var privatePath = Path.Combine(output, EcdsaKeys.PrivateKeyFileName);
    var publicPath = Path.Combine(output, EcdsaKeys.PublicKeyFileName);

    if (File.Exists(privatePath) && !parsed.Has("--force"))
    {
        Console.Error.WriteLine($"私钥已存在：{privatePath}（确认要覆盖请加 --force）");
        return 1;
    }

    File.WriteAllText(privatePath, privatePem);
    File.WriteAllText(publicPath, publicPem);
    TryRestrict(privatePath);

    Console.WriteLine("已生成 P-256 密钥对：");
    Console.WriteLine("  私钥：" + privatePath);
    Console.WriteLine("  公钥：" + publicPath);
    Console.WriteLine("  公钥指纹：" + EcdsaKeys.Fingerprint(publicPem));
    Console.WriteLine();
    Console.WriteLine("把公钥交给管理员（管理工具 publish --key 会登记它）；私钥只留在搭子那里。");
    return 0;
}

static int Sign(Options parsed)
{
    var keyPath = parsed.Get("--key") ?? EcdsaKeys.PrivateKeyFileName;
    var code = parsed.Get("--code") ?? (parsed.Positional.Count > 0 ? parsed.Positional[0] : null);
    if (string.IsNullOrWhiteSpace(code))
    {
        Console.Error.WriteLine("用法：sign --key 私钥.pem --code SL1.XXXX.XXXX.1699999999");
        return 2;
    }

    if (!File.Exists(keyPath))
    {
        Console.Error.WriteLine("找不到私钥文件：" + Path.GetFullPath(keyPath));
        return 2;
    }

    var privatePem = File.ReadAllText(keyPath);
    if (!EcdsaKeys.LooksLikePrivateKey(privatePem))
    {
        Console.Error.WriteLine("这不是 ECDSA 私钥 PEM（应以 BEGIN PRIVATE KEY 开头）。");
        return 2;
    }

    if (!ChallengeCodec.TryParse(code, out var parts))
    {
        Console.Error.WriteLine("挑战码格式不对。它应该长这样：SL1.1A2B3C4D.KKKKKKKK.1760000000");
        return 2;
    }

    var normalized = ChallengeCodec.Normalize(code);
    var signature = EcdsaKeys.SignPayload(privatePem, normalized);

    Console.WriteLine("挑战码校验通过：");
    Console.WriteLine($"  会话：{parts.SessionShort}");
    Console.WriteLine($"  签发时间：{DateTimeOffset.FromUnixTimeSeconds(parts.IssuedUnix).ToLocalTime():yyyy-MM-dd HH:mm:ss}");
    Console.WriteLine();
    Console.WriteLine("签名（把它原样发回给对方，粘贴到紧急出口窗口）：");
    Console.WriteLine(signature);
    Console.WriteLine();
    Console.WriteLine("提示：签名只对这一次挑战有效，用过即作废，并且会在服务端留下违约记录。");
    return 0;
}

static int Verify(Options parsed)
{
    var keyPath = parsed.Get("--key") ?? EcdsaKeys.PublicKeyFileName;
    var code = parsed.Get("--code");
    var signature = parsed.Get("--sig");
    if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(signature))
    {
        Console.Error.WriteLine("用法：verify --key 公钥.pem --code SL1.... --sig 签名");
        return 2;
    }

    if (!File.Exists(keyPath))
    {
        Console.Error.WriteLine("找不到公钥文件：" + Path.GetFullPath(keyPath));
        return 2;
    }

    var publicPem = File.ReadAllText(keyPath);
    var ok = EcdsaKeys.VerifyPayload(publicPem, ChallengeCodec.Normalize(code), signature);
    Console.WriteLine(ok ? "验签通过。" : "验签失败：签名和这把公钥/这个挑战码不匹配。");
    return ok ? 0 : 1;
}

static int Confirm(Options parsed)
{
    var inviteCode = parsed.Get("--invite") ?? (parsed.Positional.Count > 0 ? parsed.Positional[0] : null);
    if (string.IsNullOrWhiteSpace(inviteCode))
    {
        Console.Error.WriteLine("用法：confirm --invite SLI1.... [--name 称呼] [--out 目录] [--force]");
        return 2;
    }

    if (!InvitationCodec.TryParse(inviteCode, out var invitation, out var parseError) || invitation is null)
    {
        Console.Error.WriteLine("邀请码解析失败：" + (parseError ?? "格式不对，应当以 SLI1. 开头。"));
        return 2;
    }

    var output = parsed.Get("--out") ?? Directory.GetCurrentDirectory();
    Directory.CreateDirectory(output);

    var privatePath = Path.Combine(output, EcdsaKeys.PrivateKeyFileName);
    var publicPath = Path.Combine(output, EcdsaKeys.PublicKeyFileName);
    if (File.Exists(privatePath) && !parsed.Has("--force"))
    {
        Console.Error.WriteLine($"私钥已存在：{privatePath}（确认要覆盖请加 --force）");
        return 1;
    }

    var (privatePem, publicPem) = EcdsaKeys.GenerateP256();
    File.WriteAllText(privatePath, privatePem);
    File.WriteAllText(publicPath, publicPem);
    TryRestrict(privatePath);

    var name = parsed.Get("--name");
    if (string.IsNullOrWhiteSpace(name))
    {
        name = string.IsNullOrWhiteSpace(invitation.Name) ? "监督人" : invitation.Name;
    }

    var confirmation = new Confirmation
    {
        InviteId = invitation.InviteId,
        Device = invitation.Device,
        Nonce = invitation.Nonce,
        Role = invitation.Role,
        Name = name,
        PublicKeyPem = publicPem,
        IssuedUtc = DateTimeOffset.UtcNow,
    };
    var code = ConfirmationCodec.Create(confirmation, privatePem);

    Console.WriteLine("已为这条邀请生成密钥并签好确认码：");
    Console.WriteLine($"  角色：{KeyRoleText.Describe(invitation.Role)}（{name}）");
    Console.WriteLine($"  私钥：{privatePath}（自己留着，不要发给别人）");
    Console.WriteLine($"  公钥指纹：{EcdsaKeys.Fingerprint(publicPem)}");
    Console.WriteLine();
    Console.WriteLine("确认码（整段发给邀请人，让对方粘到「强制模式」页）：");
    Console.WriteLine(code);
    return 0;
}

static int UnlockResponse(Options parsed)
{
    var keyPath = parsed.Get("--key") ?? EcdsaKeys.PrivateKeyFileName;
    var challenge = parsed.Get("--challenge") ?? parsed.Get("--code")
        ?? (parsed.Positional.Count > 0 ? parsed.Positional[0] : null);
    if (string.IsNullOrWhiteSpace(challenge))
    {
        Console.Error.WriteLine("用法：unlock-response --key 私钥.pem --challenge SL1.XXXX.XXXX.1699999999");
        return 2;
    }

    if (!File.Exists(keyPath))
    {
        Console.Error.WriteLine("找不到私钥文件：" + Path.GetFullPath(keyPath));
        return 2;
    }

    var privatePem = File.ReadAllText(keyPath);
    if (!EcdsaKeys.LooksLikePrivateKey(privatePem))
    {
        Console.Error.WriteLine("这不是 ECDSA 私钥 PEM（应以 BEGIN PRIVATE KEY 开头）。");
        return 2;
    }

    if (!ChallengeCodec.TryParse(challenge, out var parts))
    {
        Console.Error.WriteLine("挑战码格式不对。它应该长这样：SL1.1A2B3C4D.KKKKKKKK.1760000000");
        return 2;
    }

    var code = UnlockResponseCodec.Create(challenge, privatePem);
    Console.WriteLine($"挑战码校验通过：会话 {parts.SessionShort}，签发于 {DateTimeOffset.FromUnixTimeSeconds(parts.IssuedUnix).ToLocalTime():yyyy-MM-dd HH:mm:ss}");
    Console.WriteLine();
    Console.WriteLine("解锁应答码（整段发回给对方，粘贴到「紧急出口」窗口）：");
    Console.WriteLine(code);
    return 0;
}

static void TryRestrict(string path)
{
    try
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
    catch (Exception)
    {
        // 权限收紧失败不影响密钥生成，提示用户自己注意保管。
    }
}

static void PrintHelp()
{
    Console.WriteLine("""
StudyLock 紧急出口签名工具

  keygen [--out 目录] [--force]
      生成 P-256 密钥对：buddy-private.pem 自己留着，buddy-public.pem 交给管理员登记。

  sign --key buddy-private.pem --code SL1.1A2B3C4D.KKKKKKKK.1760000000
      给被锁的人屏幕上的挑战码签名，输出 Base64Url 签名。

  verify --key buddy-public.pem --code SL1.... --sig 签名
      校验一个签名（排查用）。

  confirm --invite SLI1.... [--name 称呼] [--out 目录] [--force]
      不方便用浏览器时：本地生成密钥对并签出 SLC1 确认码，把确认码发回给邀请人。
      私钥仍然只留在你这里；生成的密钥会写到 --out（默认当前目录）。

  unlock-response --key buddy-private.pem --challenge SL1.XXXX.XXXX.1699999999
      不方便用浏览器时：直接生成 SLU1 解锁应答码，整段发回给被锁的人。
""");
}

internal sealed class Options
{
    public string Command { get; private set; } = string.Empty;

    public List<string> Positional { get; } = [];

    public bool IsHelp { get; private set; }

    private Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    private HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string name) => Values.TryGetValue(name, out var value) ? value : null;

    public bool Has(string name) => Flags.Contains(name);

    public static Options Parse(string[] args)
    {
        var result = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h" or "/?")
            {
                return new Options { IsHelp = true };
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    result.Values[arg] = args[++i];
                }
                else
                {
                    result.Flags.Add(arg);
                }

                continue;
            }

            if (result.Command.Length == 0)
            {
                result.Command = arg;
            }
            else
            {
                result.Positional.Add(arg);
            }
        }

        return result;
    }
}