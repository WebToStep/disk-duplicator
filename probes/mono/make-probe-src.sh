#!/bin/sh
# T-U04 probe: copy src/*.cs (without the WPF files) to <dest> and apply the smallest patches that let the engine CLI run under
# Mono on plain files. src/ itself is never changed. Every patch here is a place where stage 2 needs the platform layer.
#   probes/mono/make-probe-src.sh <dest>      (Git Bash on Windows, or any sh with perl)
# Then: compile-engine.ps1 -Src <dest> -Extra "WpfShim.cs;NativeLinuxShim.cs;CryptoLinuxShim.cs;Posix.cs"
set -e
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
DEST="$1"; [ -n "$DEST" ] || { echo "usage: $0 <dest>"; exit 2; }
mkdir -p "$DEST"; rm -f "$DEST"/*.cs
cp "$ROOT"/src/*.cs "$DEST"/
rm "$DEST"/Ui.cs "$DEST"/UiPartitions.cs "$DEST"/UpdateGlow.cs
cd "$DEST"
# 1. Program.Main and Cli.Run call kernel32 unconditionally (SetErrorMode, AttachConsole).
perl -pi -e 's/^(\s*)Native\.SetErrorMode\(1\);/$1if (Native.OnWindows) Native.SetErrorMode(1);/' Program.cs
perl -pi -e 's/Native\.AttachConsole\(-1\);/if (Native.OnWindows) Native.AttachConsole(-1);/' Program.cs
# 2. The kernel32 file calls behind RawDevice get managed wrappers (NativeLinuxShim.cs); the P/Invokes keep their entry points.
perl -pi -e 's/internal static unsafe class Native\b/internal static unsafe partial class Native/' Native.cs
perl -0pi -e 's/\[DllImport\("kernel32\.dll"([^\]]*)\)\]\s*\n(\s*public static extern \S+ )(CreateFileW|ReadFile|WriteFile|DeviceIoControl|GetFileSizeEx|SetFilePointerEx|SetEndOfFile|FlushFileBuffers)\(/[DllImport("kernel32.dll"$1, EntryPoint = "$3")]\n$2Win_$3(/g' Native.cs
n=$(grep -c 'Win_' Native.cs || true)
echo "probe sources in $DEST; kernel32 file calls wrapped: $n (expected 8)"
# 3. Engine.ReplaceImage renames the finished .partial image with kernel32 MoveFileExW; on Linux rename(2) (NativeLinuxShim.cs).
perl -pi -e 's/if \(MoveFileExW\(partial, imagePath, MOVEFILE_REPLACE_EXISTING \| MOVEFILE_WRITE_THROUGH\)\)/if (Native.OnWindows ? MoveFileExW(partial, imagePath, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) : Native.LinuxRename(partial, imagePath))/' Engine.cs
grep -q 'Native.LinuxRename' Engine.cs || { echo "patch 3 did not apply"; exit 1; }
# 4. AES-GCM: the CNG class becomes BcryptAesGcm; CryptoLinuxShim.cs supplies AesGcm (CNG on Windows, OpenSSL elsewhere).
perl -pi -e 's/internal sealed unsafe class AesGcm : IDisposable/internal sealed unsafe class BcryptAesGcm : IDisposable/; s/public AesGcm\(byte\[\] key\)/public BcryptAesGcm(byte[] key)/' Crypto.cs
grep -q 'class BcryptAesGcm' Crypto.cs || { echo "patch 4 did not apply"; exit 1; }
echo "patches 1-4 applied"
