using System.Runtime.InteropServices;
using System.Text;

namespace Nimbus.Core;

/// <summary>
/// Whether this copy of Nimbus runs from an MSIX package (the Microsoft Store build). The Store installs, updates and removes the app
/// itself and re-signs the package, so a packaged copy must not update itself, start the GitHub installer or write its own start-up
/// entries, and it must load files from its package instead of from %LOCALAPPDATA%\Nimbus\app.
/// </summary>
public static class PackageIdentity
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int length, StringBuilder name);

    private const int AppModelErrorNoPackage = 15700;

    private static readonly Lazy<bool> Packaged = new(() =>
    {
        try
        {
            int length = 0;
            return GetCurrentPackageFullName(ref length, null) != AppModelErrorNoPackage;
        }
        catch { return false; }
    });

    /// <summary>True for the Microsoft Store (MSIX) build, false for the installer, a source build or a portable copy.</summary>
    public static bool IsPackaged => Packaged.Value;
}
