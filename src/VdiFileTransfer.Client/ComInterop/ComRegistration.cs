using Microsoft.Win32;

namespace VdiFileTransfer.Client.ComInterop;

/// <summary>
/// Handles COM LocalServer32 registration of the DVC plugin so mstsc.exe discovers and loads it.
/// 
/// Registry structure (per-user, no admin needed):
///   HKCU\Software\Microsoft\Terminal Server Client\Default\AddIns\VdiFileTransfer
///     Name = "{CLSID of DvcPlugin}"
///   HKCU\Software\Classes\CLSID\{CLSID}\LocalServer32
///     (Default) = "path\to\vdi-transfer-client.exe"
/// </summary>
public static class ComRegistration
{
    private const string PluginClsid = "{B2F3D8A1-7C4E-4F5A-9B1D-3E8F2A6C7D01}";
    private const string AddInsRegPath =
        @"Software\Microsoft\Terminal Server Client\Default\AddIns\VdiFileTransfer";
    private static readonly string ClsidRegPath =
        $@"Software\Classes\CLSID\{PluginClsid}";

    /// <summary>
    /// Registers the plugin in the Windows registry (per-user, HKCU).
    /// No Administrator privileges needed.
    /// </summary>
    public static bool Register()
    {
        try
        {
            var exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exePath))
            {
                Console.Error.WriteLine("  [ERROR] Could not determine executable path.");
                return false;
            }

            // 1. Register the AddIn so mstsc.exe knows about our CLSID
            using (var key = Registry.CurrentUser.CreateSubKey(AddInsRegPath))
            {
                if (key == null)
                {
                    Console.Error.WriteLine("  [ERROR] Failed to create AddIns registry key.");
                    return false;
                }
                key.SetValue("Name", PluginClsid, RegistryValueKind.String);
            }

            // 2. Register LocalServer32 so COM knows where the EXE is
            using (var key = Registry.CurrentUser.CreateSubKey(ClsidRegPath))
            {
                key?.SetValue(null, "VdiFileTransfer.Client.ComInterop.DvcPlugin", RegistryValueKind.String);
            }

            using (var key = Registry.CurrentUser.CreateSubKey(ClsidRegPath + @"\LocalServer32"))
            {
                if (key == null)
                {
                    Console.Error.WriteLine("  [ERROR] Failed to create LocalServer32 registry key.");
                    return false;
                }
                // Quote the path and append the serve command
                key.SetValue(null, $"\"{exePath}\" serve", RegistryValueKind.String);
            }

            Console.WriteLine("  ✓ Plugin registered successfully.");
            Console.WriteLine($"    AddIn:  HKCU\\{AddInsRegPath}");
            Console.WriteLine($"    CLSID:  {PluginClsid}");
            Console.WriteLine($"    Server: {exePath}");
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            Console.Error.WriteLine("  [ERROR] Access denied.");
            return false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [ERROR] Registration failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Unregisters the plugin from the Windows registry.
    /// </summary>
    public static bool Unregister()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(AddInsRegPath, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(ClsidRegPath, throwOnMissingSubKey: false);
            Console.WriteLine("  ✓ Plugin unregistered successfully.");
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            Console.Error.WriteLine("  [ERROR] Access denied.");
            return false;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [ERROR] Unregistration failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Checks if the plugin is currently registered.
    /// </summary>
    public static bool IsRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AddInsRegPath);
            return key?.GetValue("Name")?.ToString() == PluginClsid;
        }
        catch
        {
            return false;
        }
    }
}
