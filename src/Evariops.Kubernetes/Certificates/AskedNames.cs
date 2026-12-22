using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Evariops.Kubernetes.Certificates;

/// <summary>
/// The subject alternative names a signing request asks for. .NET enumerates the DNS names and the addresses of the
/// extension and says nothing of its other forms, which a certificate would carry all the same: they are read here.
/// </summary>
internal sealed class AskedNames
{
    private const string SubjectAlternativeName = "2.5.29.17";

    private AskedNames()
    {
    }

    public List<string> DnsNames { get; } = [];

    public List<IPAddress> Addresses { get; } = [];

    /// <summary>A name of another form, the first found; <see langword="null"/> when there is none.</summary>
    public string? OtherForm { get; private set; }

    /// <exception cref="CryptographicException">The extension does not read.</exception>
    public static AskedNames Of(CertificateRequest request)
    {
        var names = new AskedNames();
        foreach (X509Extension extension in request.CertificateExtensions)
        {
            if (extension.Oid?.Value != SubjectAlternativeName)
            {
                continue;
            }
            var known = new X509SubjectAlternativeNameExtension(extension.RawData);
            names.DnsNames.AddRange(known.EnumerateDnsNames());
            names.Addresses.AddRange(known.EnumerateIPAddresses());
            names.OtherForm ??= Other(extension.RawData);
        }
        return names;
    }

    // GeneralNames ::= SEQUENCE OF GeneralName, a choice between the context-specific tags 0 to 8 (RFC 5280, 4.2.1.6).
    private static string? Other(byte[] extension)
    {
        try
        {
            AsnReader names = new AsnReader(extension, AsnEncodingRules.DER).ReadSequence();
            while (names.HasData)
            {
                Asn1Tag tag = names.PeekTag();
                names.ReadEncodedValue();
                if (tag.TagClass != TagClass.ContextSpecific || tag.TagValue is not (2 or 7))
                {
                    return tag.TagValue switch
                    {
                        0 => "a user principal name, or another name of its own form",
                        1 => "an e-mail address",
                        4 => "a directory name",
                        6 => "a URI",
                        _ => $"a name of the form {tag.TagValue}",
                    };
                }
            }
            return null;
        }
        catch (AsnContentException exception)
        {
            throw new CryptographicException("The subject alternative names do not read.", exception);
        }
    }
}
