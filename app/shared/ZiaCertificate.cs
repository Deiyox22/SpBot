using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace A2B.App;

/// <summary>
/// The certificate that lets the relay stand between RetroZia's client and its server on this machine (see the relay's ZiaListener.cs).
/// Chromium (the client) only trusts what an authority signed, so one is made here for this single use: limited to auth.ziagames.net, its
/// key never written and gone as soon as it has signed, so it can sign nothing else. The certificate's own key cannot be exported.
/// Put in with the player's consent the first time RetroZia is chosen (Windows asks too); taken out with a button of the same choice.
/// </summary>
internal static class ZiaCertificate
{
    private const string Subject = "CN=auth.ziagames.net, O=A2B";
    private const string RootSubject = "CN=A2B pour auth.ziagames.net, O=A2B";
    private const string KeyName = "A2B RetroZia";

    /// <summary>Whether it is in place and valid for a while still.</summary>
    public static bool Installed()
    {
        try
        {
            var roots = Ours(StoreName.Root, RootSubject);
            return Ours(StoreName.My, Subject).Any(c => c.HasPrivateKey && c.NotAfter > DateTime.Now.AddDays(7) && roots.Any(r => Signed(r, c)));
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Whether anything of it is left on this machine.</summary>
    public static bool Present()
    {
        try
        {
            return Ours(StoreName.My, Subject).Count > 0 || Ours(StoreName.Root, RootSubject).Count > 0;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Makes it and trusts it (Windows shows its own warning: not from the interface's thread). Null when done, otherwise why not.</summary>
    public static string? Install()
    {
        try
        {
            if (Present() && !Remove())
            {
                return "l'ancien certificat n'a pas pu être retiré.";
            }

            var how = new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.None, KeyCreationOptions = CngKeyCreationOptions.OverwriteExistingKey };
            how.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
            using var stored = CngKey.Create(CngAlgorithm.Rsa, KeyName, how);
            using var key = new RSACng(stored);
            var (root, leaf) = Make(key);
            using (root)
            using (leaf)
            {
                // The authority first: refused by the player, nothing else is left.
                using (var roots = new X509Store(StoreName.Root, StoreLocation.CurrentUser))
                {
                    roots.Open(OpenFlags.ReadWrite);
                    roots.Add(root);
                }

                using var own = new X509Store(StoreName.My, StoreLocation.CurrentUser);
                own.Open(OpenFlags.ReadWrite);
                own.Add(leaf);
            }

            return Installed() ? null : "Windows ne l'a pas gardé.";
        }
        catch (Exception e) when (e is CryptographicException or UnauthorizedAccessException)
        {
            Remove();
            return e.Message;
        }
    }

    /// <summary>The authority (without its key, which ends here) and the certificate it signed for <paramref name="key"/>.</summary>
    internal static (X509Certificate2 Root, X509Certificate2 Leaf) Make(RSA key)
    {
        var from = DateTimeOffset.Now.AddDays(-1);
        var until = DateTimeOffset.Now.AddYears(3);
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest(RootSubject, rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        rootRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        rootRequest.CertificateExtensions.Add(new X509Extension("2.5.29.30", OnlyHost(), true));
        var rootId = new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false);
        rootRequest.CertificateExtensions.Add(rootId);
        using var signing = rootRequest.CreateSelfSigned(from, until);

        var request = new CertificateRequest(Subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(HostsFile.Zia);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromSubjectKeyIdentifier(rootId));
        using var signed = request.Create(signing, from, signing.NotAfter, RandomNumberGenerator.GetBytes(16));
        return (X509CertificateLoader.LoadCertificate(signing.RawData), signed.CopyWithPrivateKey(key));
    }

    /// <summary>Takes out the certificate, its authority (Windows asks) and its key. False when something is left.</summary>
    public static bool Remove()
    {
        try
        {
            foreach (var (name, subject) in new[] { (StoreName.Root, RootSubject), (StoreName.My, Subject) })
            {
                using var store = new X509Store(name, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                foreach (var one in store.Certificates.Where(c => c.Subject == subject).ToList())
                {
                    store.Remove(one);
                }
            }

            if (CngKey.Exists(KeyName))
            {
                using var key = CngKey.Open(KeyName);
                key.Delete();
            }

            return !Present();
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>The "name constraints" of the authority: this one host, and nothing else.</summary>
    private static byte[] OnlyHost()
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0)))
        using (writer.PushSequence())
        {
            writer.WriteCharacterString(UniversalTagNumber.IA5String, HostsFile.Zia, new Asn1Tag(TagClass.ContextSpecific, 2));
        }

        return writer.Encode();
    }

    private static bool Signed(X509Certificate2 root, X509Certificate2 leaf)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(leaf);
    }

    private static List<X509Certificate2> Ours(StoreName name, string subject)
    {
        using var store = new X509Store(name, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.Where(c => c.Subject == subject).ToList();
    }
}
