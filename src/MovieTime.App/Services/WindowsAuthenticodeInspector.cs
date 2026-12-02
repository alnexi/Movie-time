using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MovieTime.Core.Updates;

namespace MovieTime.App.Services;

/// <summary>
/// Inspects Windows Authenticode digital signatures via Win32 WinVerifyTrust.
/// Reports unsigned binaries honestly as NotSigned (since River release builds do not currently
/// attach a code-signing certificate), while catching corrupted or untrusted signatures if present.
/// </summary>
public sealed class WindowsAuthenticodeInspector : IAuthenticodeInspector
{
    private const int ErrorSuccess = 0;
    private const int TrustEProviderUnknown = unchecked((int)0x800B0001);
    private const int TrustEActionUnknown = unchecked((int)0x800B0002);
    private const int TrustESubjectFormUnknown = unchecked((int)0x800B0003);
    private const int TrustENoSignature = unchecked((int)0x800B0100);
    private const int TrustEBadDigest = unchecked((int)0x80096010);
    private const int TrustEExplicitDistrust = unchecked((int)0x800B0111);
    private const int TrustESubjectNotTrusted = unchecked((int)0x800B0004);
    private const int CertERevoked = unchecked((int)0x800B010C);
    private const int CertEUntrustedRoot = unchecked((int)0x800B0109);

    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private readonly ILogger<WindowsAuthenticodeInspector> _logger;

    public WindowsAuthenticodeInspector(ILogger<WindowsAuthenticodeInspector>? logger = null)
    {
        _logger = logger ?? NullLogger<WindowsAuthenticodeInspector>.Instance;
    }

    public (AuthenticodeStatus Status, string Detail) InspectSignature(string filePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (AuthenticodeStatus.NotChecked, "Authenticode signature checks require Windows.");
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (AuthenticodeStatus.InvalidSignature, "Target file does not exist for signature inspection.");
        }

        IntPtr filePathPtr = IntPtr.Zero;
        IntPtr fileInfoPtr = IntPtr.Zero;

        try
        {
            filePathPtr = Marshal.StringToCoTaskMemUni(filePath);
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePathPtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };

            fileInfoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

            var trustData = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 1, // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x00000010 | 0x00000040 // WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL
            };

            Guid action = WinTrustActionGenericVerifyV2;
            int result = WinVerifyTrust(IntPtr.Zero, ref action, ref trustData);

            // Always close the WinVerifyTrust state handle
            trustData.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref action, ref trustData);

            return result switch
            {
                ErrorSuccess => (AuthenticodeStatus.Valid, "Valid Authenticode signature verified by Windows."),
                TrustENoSignature => (AuthenticodeStatus.NotSigned, "Unsigned binary (code-signing certificate is not configured on repository builds)."),
                TrustEProviderUnknown or TrustEActionUnknown or TrustESubjectFormUnknown =>
                    (AuthenticodeStatus.NotChecked, $"Authenticode trust provider unavailable for inspection (0x{result:X8})."),
                TrustEExplicitDistrust or TrustESubjectNotTrusted or CertERevoked or CertEUntrustedRoot =>
                    (AuthenticodeStatus.UntrustedPublisher, $"Windows reported an untrusted or revoked signature (0x{result:X8})."),
                TrustEBadDigest =>
                    (AuthenticodeStatus.InvalidSignature, "Digital signature digest mismatch; file may have been tampered with."),
                _ =>
                    (AuthenticodeStatus.InvalidSignature, $"Authenticode verification returned error 0x{result:X8}.")
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected failure inspecting Authenticode signature for {Path}.", filePath);
            return (AuthenticodeStatus.NotChecked, "Unable to inspect digital signature.");
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(fileInfoPtr);
            if (filePathPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(filePathPtr);
        }
    }

    // Do not combine [MarshalAs(UnmanagedType.LPStruct)] with 'ref Guid': ref Guid already passes GUID*.
    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(
        IntPtr hwnd,
        ref Guid pgActionID,
        ref WINTRUST_DATA pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }
}
