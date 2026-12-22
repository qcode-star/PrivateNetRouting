using System.IO.Compression;
using System.Xml.Linq;

namespace PrivateNetRouting.Core.Updater;

/// <summary>Identity from the package AppxManifest.xml (verified against the installed one before install).</summary>
public sealed record MsixIdentity(string Name, string Version, string Publisher, string Architecture);

public static class MsixPackage
{
    /// <summary>
    /// Reads Identity from the AppxManifest.xml inside the package; null — no manifest (not a standalone
    /// MSIX, cannot be installed manually).
    /// </summary>
    public static MsixIdentity? TryReadIdentity(string packagePath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(packagePath);
            var entry = zip.GetEntry("AppxManifest.xml");
            if (entry is null)
            {
                return null;
            }

            using var stream = entry.Open();
            var root = XDocument.Load(stream).Root
                ?? throw new PackageVerificationException("AppxManifest.xml has no root element");
            var identity = root.Element(XName.Get("Identity", root.Name.NamespaceName))
                ?? throw new PackageVerificationException("AppxManifest.xml has no Identity element");
            return new MsixIdentity(
                (string?)identity.Attribute("Name") ?? "",
                (string?)identity.Attribute("Version") ?? "",
                (string?)identity.Attribute("Publisher") ?? "",
                (string?)identity.Attribute("ProcessorArchitecture") ?? "");
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException)
        {
            // a file of the right size but not a valid ZIP/XML is a broken download, not a
            // transient I/O error: the verification layer discards it from the cache
            throw new PackageVerificationException($"the package is damaged: {ex.Message}");
        }
    }
}
