using System.IO;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ZenkaiBooster.Core;

/// <summary>UAC helpers: elevation check and relaunch of this executable with the "runas" verb.</summary>
public static class Elevation
{
    private const string Src = "Elevation";
    private const int ERROR_CANCELLED = 1223;

    private static readonly Lazy<bool> Elevated = new(QueryElevation);

    /// <summary>True when the process token is elevated (full administrator token).</summary>
    public static bool IsElevated => Elevated.Value;

    /// <summary>
    /// Starts this executable elevated (ShellExecute verb "runas") with the given arguments.
    /// Returns false if the user cancelled the UAC prompt (Win32 error 1223) or the start failed.
    /// </summary>
    public static bool RelaunchElevated(string arguments)
    {
        try
        {
            if (!TryBuildSelfLaunch(arguments ?? "", out string fileName, out string args))
            {
                Log.Error(Src, "Pfad der eigenen Programmdatei unbekannt – Neustart mit Administratorrechten nicht möglich");
                return false;
            }

            var psi = new ProcessStartInfo(fileName, args)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory
            };
            using var process = Process.Start(psi);
            Log.Info(Src, $"Neustart mit Administratorrechten angefordert: \"{fileName}\" {args}");
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ERROR_CANCELLED)
        {
            Log.Info(Src, "Benutzerkontensteuerung (UAC) wurde abgebrochen");
            return false;
        }
        catch (Exception ex)
        {
            Log.Error(Src, "Neustart mit Administratorrechten fehlgeschlagen", ex);
            return false;
        }
    }

    /// <summary>
    /// Command line to start this application again. Handles the framework-dependent "dotnet app.dll" case,
    /// where <see cref="Environment.ProcessPath"/> is the dotnet host instead of our apphost.
    /// </summary>
    internal static bool TryBuildSelfLaunch(string arguments, out string fileName, out string fullArguments)
    {
        fileName = Environment.ProcessPath ?? "";
        fullArguments = arguments;
        if (string.IsNullOrEmpty(fileName)) return false;

        if (string.Equals(Path.GetFileNameWithoutExtension(fileName), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string? dll = System.Reflection.Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(dll)) return false;
            fullArguments = $"\"{dll}\" {arguments}".TrimEnd();
        }
        return true;
    }

    private static bool QueryElevation()
    {
        try
        {
            if (ElevationNative.OpenProcessToken(ElevationNative.GetCurrentProcess(), ElevationNative.TOKEN_QUERY, out var token))
            {
                using (token)
                {
                    if (ElevationNative.GetTokenInformation(token, ElevationNative.TokenElevation, out uint elevation,
                            sizeof(uint), out _))
                        return elevation != 0;
                    Log.Warn(Src, $"GetTokenInformation(TokenElevation) fehlgeschlagen, Fehler {Marshal.GetLastWin32Error()}");
                }
            }
            else
            {
                Log.Warn(Src, $"OpenProcessToken fehlgeschlagen, Fehler {Marshal.GetLastWin32Error()}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Elevationsstatus über Token nicht ermittelbar", ex);
        }

        // Fallback: role check (true only for an elevated/full admin token under UAC).
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex)
        {
            Log.Warn(Src, "Administratorrolle nicht ermittelbar – nehme 'nicht erhöht' an", ex);
            return false;
        }
    }

    private static class ElevationNative
    {
        public const uint TOKEN_QUERY = 0x0008;
        public const int TokenElevation = 20; // TOKEN_INFORMATION_CLASS; TOKEN_ELEVATION is a single DWORD

        [DllImport("kernel32.dll", ExactSpelling = true)]
        public static extern IntPtr GetCurrentProcess(); // pseudo handle, must not be closed

        [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out SafeAccessTokenHandle tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetTokenInformation(SafeAccessTokenHandle tokenHandle, int tokenInformationClass,
            out uint tokenInformation, uint tokenInformationLength, out uint returnLength);
    }
}
