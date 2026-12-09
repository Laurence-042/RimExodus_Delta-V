param(
    [ValidateSet('Prepare','PrepareDirectory','Protect','Restore','Probe','Run','ChildProbe','ChildRun')][string]$Action = 'Probe',
    [string]$GameRoot = 'D:\SteamLibrary\steamapps\common\RimWorld',
    [string]$RunRoot
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$outputBase = Join-Path $repo 'Source/obj/RigidGeometryExperiment/CombatRuntime'
$state = Join-Path $outputBase 'isolation'
$credentialPath = Join-Path $state 'credential.xml'
$identityPath = Join-Path $state 'identity.json'
$game = [IO.Path]::GetFullPath($GameRoot).TrimEnd('\')
$script:aclJournal = $null
$executionRoot = 'C:\ProgramData\RimExodusDeltaVBench'

# Handle-based DACL writes intentionally avoid automatic directory propagation.
# OPEN_REPARSE_POINT operates on a link itself, never on its external target.
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class CombatNativeSecurity {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("advapi32.dll", SetLastError=true)]
    static extern bool GetKernelObjectSecurity(SafeFileHandle handle, uint info, byte[] sd, uint length, out uint needed);
    [DllImport("advapi32.dll", SetLastError=true)]
    static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint info, byte[] sd);
    public static byte[] Read(string path) {
        using (var h = CreateFile(path, 0x20000, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero)) {
            if(h.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), path);
            uint n; GetKernelObjectSecurity(h, 4, null, 0, out n);
            var sd = new byte[n];
            if(!GetKernelObjectSecurity(h, 4, sd, n, out n)) throw new Win32Exception(Marshal.GetLastWin32Error(), path);
            return sd;
        }
    }
    public static void Write(string path, byte[] sd) {
        // Exact handle write is intentional: SetSecurityInfo recomputes parent inheritance
        // even with MAXIMUM_ALLOWED. Here all pre-existing ACEs must remain byte-identical.
        using (var h = CreateFile(path, 0x40000, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero)) {
            if(h.IsInvalid || !SetKernelObjectSecurity(h, 4, sd)) throw new Win32Exception(Marshal.GetLastWin32Error(), path);
        }
    }
    public static int OpenError(string path, uint access) {
        using(var h = CreateFile(path, access, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero)) {
            return h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        }
    }
}
public sealed class CombatNativeProcess : IDisposable {
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct Startup {
        public int cb; public string reserved, desktop, title;
        public uint x,y,xSize,ySize,xChars,yChars,fill,flags; public short show,reserved2;
        public IntPtr reservedPtr,input,output,error;
    }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public IntPtr process,thread; public uint pid,tid; }
    [StructLayout(LayoutKind.Sequential)] struct BasicLimits {
        public long processTime,jobTime; public uint flags; public UIntPtr min,max;
        public uint active; public UIntPtr affinity; public uint priority,scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] struct Io { public ulong a,b,c,d,e,f; }
    [StructLayout(LayoutKind.Sequential)] struct Limits { public BasicLimits basic; public Io io; public UIntPtr process,job,peakProcess,peakJob; }
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)] static extern bool CreateProcessWithLogonW(string user,string domain,IntPtr password,uint logon,string exe,System.Text.StringBuilder command,uint flags,IntPtr environment,string cwd,ref Startup startup,out ProcessInfo info);
    [DllImport("kernel32.dll", SetLastError=true)] static extern IntPtr CreateJobObject(IntPtr sa,string name);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool SetInformationJobObject(IntPtr job,int kind,ref Limits limits,uint size);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll")] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle,uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr process,out uint code);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr process,uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    IntPtr job,process;
    public uint Id { get; private set; }
    public CombatNativeProcess(string user,string domain,System.Security.SecureString password,string exe,string command,string cwd) {
        job=CreateJobObject(IntPtr.Zero,null);
        var limits=new Limits(); limits.basic.flags=0x2000; // KILL_ON_JOB_CLOSE, no breakaway.
        if(job==IntPtr.Zero || !SetInformationJobObject(job,9,ref limits,(uint)Marshal.SizeOf(limits))) { Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
        var startup=new Startup(); startup.cb=Marshal.SizeOf(startup); startup.flags=1; startup.show=0;
        ProcessInfo info; var secret=Marshal.SecureStringToGlobalAllocUnicode(password);
        try {
            if(!CreateProcessWithLogonW(user,domain,secret,1,exe,new System.Text.StringBuilder(command),0x08000004,IntPtr.Zero,cwd,ref startup,out info)) { Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
        } finally { Marshal.ZeroFreeGlobalAllocUnicode(secret); }
        process=info.process; Id=info.pid;
        if(!AssignProcessToJobObject(job,process)) {
            int error=Marshal.GetLastWin32Error(); TerminateProcess(process,1); CloseHandle(info.thread); Dispose(); throw new Win32Exception(error);
        }
        if(ResumeThread(info.thread)==uint.MaxValue) { CloseHandle(info.thread); Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error()); }
        CloseHandle(info.thread);
    }
    public bool Wait(uint ms) { return WaitForSingleObject(process,ms)==0; }
    public uint ExitCode { get { uint code; if(!GetExitCodeProcess(process,out code)) throw new Win32Exception(Marshal.GetLastWin32Error()); return code; } }
    public void Dispose() { if(job!=IntPtr.Zero) { CloseHandle(job); job=IntPtr.Zero; } if(process!=IntPtr.Zero) { CloseHandle(process); process=IntPtr.Zero; } }
}
'@

function Write-Json([string]$Path, $Value) { $Value | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $Path -Encoding UTF8 }
function Get-DaclSignature([Security.AccessControl.RawSecurityDescriptor]$Descriptor) {
    $bytes = New-Object byte[] $Descriptor.DiscretionaryAcl.BinaryLength
    $Descriptor.DiscretionaryAcl.GetBinaryForm($bytes,0)
    # Compare every ACE byte and inheritance protection, not Windows' bookkeeping flags.
    ([string]($Descriptor.ControlFlags -band [Security.AccessControl.ControlFlags]::DiscretionaryAclProtected)) + ':' + [Convert]::ToBase64String($bytes)
}
function Assert-NoLinkedAncestors([string]$Path) {
    $directory = [IO.DirectoryInfo]::new([IO.Path]::GetFullPath($Path))
    while ($null -ne $directory) {
        if (!$directory.Exists -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Missing or linked directory: $($directory.FullName)"
        }
        $directory = $directory.Parent
    }
}

if ($Action -in @('ChildProbe','ChildRun')) {
    # This branch runs under LOGON_WITH_PROFILE and a profile-derived environment.
    $request = Get-Content -Encoding UTF8 -LiteralPath (Join-Path $RunRoot 'request.json') -Raw | ConvertFrom-Json
    $me = [Security.Principal.WindowsIdentity]::GetCurrent()
    if ($me.User.Value -ne $request.sid) { throw 'Child token does not match the dedicated SID.' }
    if (([Security.Principal.WindowsPrincipal]::new($me)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Test process is elevated.' }
    if ($Action -eq 'ChildProbe') {
        $probeStage='profile'
        try {
            $profile = [Environment]::GetFolderPath('UserProfile')
            if ($profile -eq $request.playerProfile -or !$profile -or $env:USERPROFILE -ne $profile) { throw 'Profile isolation failed.' }
            $probeStage='execution path resolution'
            Assert-NoLinkedAncestors $RunRoot
            $ancestors=@()
            $directory=[IO.DirectoryInfo]::new([IO.Path]::GetDirectoryName($request.snapshotExe))
            while ($null -ne $directory) {
                if (![IO.Directory]::Exists($directory.FullName)) { throw "Invisible ancestor: $($directory.FullName)" }
                $enumerator=[IO.Directory]::EnumerateFileSystemEntries($directory.FullName).GetEnumerator()
                try { $null=$enumerator.MoveNext() } finally { $enumerator.Dispose() }
                $ancestors+=$directory.FullName
                $directory=$directory.Parent
            }
            $count=0
            $probeStage='installation access'
            foreach ($path in $request.protectedPaths) {
                foreach ($right in @(2,4,16,256,65536)) {
                    $errorCode = [CombatNativeSecurity]::OpenError($path,$right)
                    if ($errorCode -ne 5) { throw "Expected access denied ($right), got $errorCode at $path" }
                }
                $count++
            }
            $probeStage='frozen executable access'
            if ([CombatNativeSecurity]::OpenError($request.snapshotExe,0x120089) -ne 0) { throw 'Frozen executable is not readable.' }
            if ([CombatNativeSecurity]::OpenError($request.snapshotExe,2) -ne 5) { throw 'Frozen executable is writable.' }
            $manifest=Get-Content -Encoding UTF8 -LiteralPath (Join-Path $RunRoot 'manifest.json') -Raw | ConvertFrom-Json
            $frozenCount=0
            foreach ($inputFile in $manifest.inputs.PSObject.Properties) {
                if ([CombatNativeSecurity]::OpenError($inputFile.Name,0x120089) -ne 0 -or
                    [CombatNativeSecurity]::OpenError($inputFile.Name,2) -ne 5 -or
                    [CombatNativeSecurity]::OpenError($inputFile.Name,65536) -ne 5) { throw "Frozen input permissions differ: $($inputFile.Name)" }
                $frozenCount++
            }
            $probeFile=Join-Path $RunRoot 'output/write-probe.txt'
            $probeStage='output write'
            [IO.File]::WriteAllText($probeFile,'isolated output')
            $probeStage='output read'
            if ([IO.File]::ReadAllText($probeFile) -ne 'isolated output') { throw 'Output read/write failed.' }
            $probeStage='output deletion'
            if ([CombatNativeSecurity]::OpenError($probeFile,65536) -ne 0) { throw 'Output file DELETE access is not granted.' }
            [IO.File]::Delete($probeFile)
            Write-Json (Join-Path $RunRoot 'output/isolation.json') @{passed=$true; sid=$me.User.Value; profile=$profile; temp=[IO.Path]::GetTempPath(); checkedObjects=$count; frozenFiles=$frozenCount; resolvedAncestors=$ancestors; processId=$PID}
            exit 0
        } catch {
            Write-Json (Join-Path $RunRoot 'output/isolation.json') @{passed=$false; stage=$probeStage; error=$_.Exception.ToString(); stack=$_.ScriptStackTrace; sid=$me.User.Value}
            exit 1
        }
    }
    $nativeArguments=@('-Headless','-NoCrashDialog',"-savedatafolder=$RunRoot/userdata", "-CombatRuntimeManifest=$RunRoot/manifest.json")
    if ($request.fault -ne 'timeout') { $nativeArguments+='-QuitAfterBoot' }
    $nativeProcess=$null; $stdout=$null; $stderr=$null
    try {
        $start=[Diagnostics.ProcessStartInfo]::new()
        $start.FileName=$request.snapshotExe
        $start.WorkingDirectory=[IO.Path]::GetDirectoryName($request.snapshotExe)
        $start.Arguments=($nativeArguments | ForEach-Object {'"'+$_+'"'}) -join ' '
        $start.UseShellExecute=$false; $start.CreateNoWindow=$true
        $start.RedirectStandardOutput=$true; $start.RedirectStandardError=$true
        $stdout=[IO.File]::Create((Join-Path $RunRoot 'output/stdout.log'))
        $stderr=[IO.File]::Create((Join-Path $RunRoot 'output/stderr.log'))
        $nativeProcess=[Diagnostics.Process]::Start($start)
        Write-Json (Join-Path $RunRoot 'output/launcher.json') @{started=$true; processId=$nativeProcess.Id; executable=$start.FileName}
        $stdoutCopy=$nativeProcess.StandardOutput.BaseStream.CopyToAsync($stdout)
        $stderrCopy=$nativeProcess.StandardError.BaseStream.CopyToAsync($stderr)
        $nativeProcess.WaitForExit()
        $stdoutCopy.GetAwaiter().GetResult(); $stderrCopy.GetAwaiter().GetResult()
        $nativeExit=$nativeProcess.ExitCode
        Write-Json (Join-Path $RunRoot 'output/launcher.json') @{started=$true; processId=$nativeProcess.Id; executable=$start.FileName; exitCode=$nativeExit}
    } catch {
        Write-Json (Join-Path $RunRoot 'output/launcher.json') @{started=($null -ne $nativeProcess); error=$_.Exception.ToString(); stack=$_.ScriptStackTrace}
        exit 1
    } finally {
        if($stdout){$stdout.Dispose()}; if($stderr){$stderr.Dispose()}; if($nativeProcess){$nativeProcess.Dispose()}
    }
    $nativeLogRoot=Join-Path ([Environment]::GetFolderPath('UserProfile')) 'AppData/LocalLow/Ludeon Studios/RimWorld by Ludeon Studios'
    if (Test-Path -LiteralPath $nativeLogRoot) {
        $null=[IO.Directory]::CreateDirectory((Join-Path $RunRoot 'output/native-logs'))
        foreach($file in [IO.Directory]::EnumerateFiles($nativeLogRoot,'*',[IO.SearchOption]::AllDirectories)) {
            if([IO.Path]::GetExtension($file) -notin @('.log','.txt','.json','.jsonl')){continue}
            $relative=$file.Substring($nativeLogRoot.Length).TrimStart('\')
            $target=Join-Path (Join-Path $RunRoot 'output/native-logs') $relative
            $null=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.File]::Copy($file,$target)
        }
    }
    exit $nativeExit
}
function Require-Administrator {
    if (!([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Prepare requires an elevated PowerShell process. No account or ACL has been changed.'
    }
}
function Get-NoFollowTree([string]$Root) {
    $rootItem = Get-Item -LiteralPath $Root -Force
    if ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Root must not be a link: $Root" }
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($rootItem.FullName)
    $rootItem
    while ($pending.Count) {
        foreach ($item in Get-ChildItem -LiteralPath $pending.Pop() -Force) {
            $item
            if ($item.PSIsContainer -and !($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { $pending.Push($item.FullName) }
        }
    }
}
function Get-Identity {
    if (!(Test-Path -LiteralPath $identityPath)) { throw 'Isolation account has not been prepared.' }
    $record = Get-Content -Encoding UTF8 -LiteralPath $identityPath -Raw | ConvertFrom-Json
    $account = Get-LocalUser -Name DeltaVBench
    if ($account.SID.Value -ne $record.sid -or !$account.Enabled) { throw 'Dedicated account SID/enabled state differs.' }
    foreach ($group in Get-LocalGroup) {
        if (@(Get-LocalGroupMember -Group $group -ErrorAction Stop | Where-Object { $_.SID.Value -eq $record.sid }).Count -and $group.SID.Value -ne 'S-1-5-32-545') {
            throw "Dedicated account has unexpected group membership: $($group.Name)"
        }
    }
    $record
}
function Add-OnlyAccountAce([string]$Path, [Security.Principal.SecurityIdentifier]$Sid, [int]$Mask, [bool]$Deny, [Security.AccessControl.AceFlags]$Flags = 0) {
    $before = [CombatNativeSecurity]::Read($Path)
    $sd = [Security.AccessControl.RawSecurityDescriptor]::new($before, 0)
    if ($null -eq $sd.DiscretionaryAcl) { throw "Null DACL is not an approved input: $Path" }
    $qualifier = if ($Deny) { [Security.AccessControl.AceQualifier]::AccessDenied } else { [Security.AccessControl.AceQualifier]::AccessAllowed }
    foreach ($ace in $sd.DiscretionaryAcl) {
        if ($ace -is [Security.AccessControl.CommonAce] -and $ace.SecurityIdentifier -eq $Sid -and $ace.AceQualifier -eq $qualifier -and $ace.AccessMask -eq $Mask -and $ace.AceFlags -eq $Flags) { return }
    }
    $ace = [Security.AccessControl.CommonAce]::new($Flags, $qualifier, $Mask, $Sid, $false, $null)
    $sd.DiscretionaryAcl.InsertAce(0, $ace)
    $after = New-Object byte[] $sd.BinaryLength
    $sd.GetBinaryForm($after, 0)
    $entry = @{path=$Path; before=[Convert]::ToBase64String($before); after=[Convert]::ToBase64String($after); sid=$Sid.Value}
    # Journal is flushed before the mutation, including interrupted/failed operations.
    if ($null -eq $script:aclJournal) {
        $stream=[IO.File]::Open((Join-Path $state 'acl.jsonl'),[IO.FileMode]::Append,[IO.FileAccess]::Write,[IO.FileShare]::Read)
        $script:aclJournal=[IO.StreamWriter]::new($stream,[Text.UTF8Encoding]::new($false))
        $script:aclJournal.AutoFlush=$true
    }
    $script:aclJournal.WriteLine(($entry | ConvertTo-Json -Compress))
    [CombatNativeSecurity]::Write($Path, $after)
    $actual = [CombatNativeSecurity]::Read($Path)
    $actualSd = [Security.AccessControl.RawSecurityDescriptor]::new($actual, 0)
    if ((Get-DaclSignature $actualSd) -ne (Get-DaclSignature $sd)) { throw "DACL verification failed: $Path" }
}

if ($Action -eq 'Prepare') {
    Require-Administrator
    $null = New-Item -ItemType Directory -Path $state -Force
    $existing = @(Get-LocalUser | Where-Object Name -eq 'DeltaVBench')
    if ($existing.Count -and !(Test-Path -LiteralPath $identityPath)) { throw 'DeltaVBench already exists without this controller identity record; refusing to adopt/reset it.' }
    if (!$existing.Count) {
        if (Test-Path -LiteralPath $identityPath) { throw 'Recorded account disappeared; refusing to recreate a different SID.' }
        $bytes = New-Object byte[] 32
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
        $password = ConvertTo-SecureString ('Dv!9' + [Convert]::ToBase64String($bytes)) -AsPlainText -Force
        [Array]::Clear($bytes,0,$bytes.Length)
        $credential = [Management.Automation.PSCredential]::new("$env:COMPUTERNAME\DeltaVBench", $password)
        $credential | Export-Clixml -LiteralPath $credentialPath
        $account = New-LocalUser -Name DeltaVBench -Password $password -Description 'Delta-V isolated native boot tests' -AccountNeverExpires
        Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $account
        Write-Json $identityPath @{sid=$account.SID.Value; name=$account.Name; createdUtc=[DateTime]::UtcNow.ToString('o'); gameRoot=$game}
    }
    $identity = Get-Identity
    Write-Host "Dedicated standard account ready: $($identity.sid)"
    exit 0
}

$identity = Get-Identity
$sid = [Security.Principal.SecurityIdentifier]::new($identity.sid)
if ($identity.gameRoot -ne $game) { throw 'Game directory differs from the approved account record.' }
if ($Action -eq 'PrepareDirectory') {
    Assert-NoLinkedAncestors ([IO.Path]::GetDirectoryName($executionRoot))
    $owner=[Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl=[Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $acl.SetOwner($owner)
    foreach ($accountSid in @($owner.Value,'S-1-5-18','S-1-5-32-544',$sid.Value)) {
        $rights=if($accountSid -eq $sid.Value){'ReadAndExecute'}else{'FullControl'}
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($accountSid),$rights,'ContainerInherit,ObjectInherit','None','Allow'))
    }
    $expected=[Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(),0)
    $marker=Join-Path $executionRoot 'controller.json'
    if (Test-Path -LiteralPath $executionRoot) {
        Assert-NoLinkedAncestors $executionRoot
        $record=Get-Content -Encoding UTF8 -LiteralPath $marker -Raw | ConvertFrom-Json
        if ($record.sid -ne $sid.Value -or $record.controllerSid -ne $owner.Value) { throw 'Execution directory belongs to another controller.' }
    } else {
        $null=New-Item -ItemType Directory -Path $executionRoot
        Assert-NoLinkedAncestors $executionRoot
        Set-Acl -LiteralPath $executionRoot -AclObject $acl
        Write-Json $marker @{sid=$sid.Value; controllerSid=$owner.Value; root=$executionRoot}
        $null=New-Item -ItemType Directory -Path (Join-Path $executionRoot 'runs')
    }
    $actual=[Security.AccessControl.RawSecurityDescriptor]::new([CombatNativeSecurity]::Read($executionRoot),0)
    if ((Get-DaclSignature $actual) -ne (Get-DaclSignature $expected)) { throw 'Execution root ACL differs; refusing to alter an existing directory.' }
    Assert-NoLinkedAncestors (Join-Path $executionRoot 'runs')
    Write-Host "Dedicated execution directory verified: $executionRoot"
    exit 0
}
if ($Action -eq 'Protect') {
    $items = @(Get-NoFollowTree $game)
    $done=0
    foreach ($item in $items) {
        Add-OnlyAccountAce $item.FullName $sid 0x10156 $true
        $done++
        if ($done % 10000 -eq 0) { Write-Host "Protected/verified $done of $($items.Count) objects." }
    }
    if ($script:aclJournal) { $script:aclJournal.Dispose(); $script:aclJournal=$null }
    Write-Json (Join-Path $state 'protected.json') @{sid=$identity.sid; gameRoot=$game; count=$items.Count; links=@($items | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } | ForEach-Object FullName); utc=[DateTime]::UtcNow.ToString('o')}
    Write-Host "Protected $($items.Count) installation objects; reparse targets were not traversed."
    exit 0
}
if ($Action -eq 'Restore') {
    $entries = @(Get-Content -Encoding UTF8 -LiteralPath (Join-Path $state 'acl.jsonl') | ForEach-Object { $_ | ConvertFrom-Json })
    [Array]::Reverse($entries)
    foreach ($entry in $entries) {
        if ($entry.sid -ne $identity.sid) { throw 'Journal SID mismatch.' }
        $current = [Security.AccessControl.RawSecurityDescriptor]::new([CombatNativeSecurity]::Read($entry.path),0)
        $before = [Security.AccessControl.RawSecurityDescriptor]::new([Convert]::FromBase64String($entry.before),0)
        $after = [Security.AccessControl.RawSecurityDescriptor]::new([Convert]::FromBase64String($entry.after),0)
        if ((Get-DaclSignature $current) -eq (Get-DaclSignature $before)) { continue }
        if ((Get-DaclSignature $current) -ne (Get-DaclSignature $after)) { throw "Concurrent ACL change; refusing to overwrite: $($entry.path)" }
        [CombatNativeSecurity]::Write($entry.path,[Convert]::FromBase64String($entry.before))
    }
    Write-Host 'Recorded ACL changes restored. Dedicated account and reports retained.'
    exit 0
}
if (!$RunRoot) { throw 'Probe/Run requires a frozen run directory.' }
$run = [IO.Path]::GetFullPath($RunRoot).TrimEnd('\')
if ([IO.Path]::GetDirectoryName($run) -ne (Join-Path $executionRoot 'runs')) { throw 'RunRoot must be directly inside the dedicated execution directory.' }
Assert-NoLinkedAncestors $run
$requestPath = Join-Path $run 'request.json'
$request = Get-Content -Encoding UTF8 -LiteralPath $requestPath -Raw | ConvertFrom-Json
if ($request.sid -ne $identity.sid) { throw 'Run request SID mismatch.' }
if ($Action -eq 'Probe') {
    # Grant traversal/read only on frozen inputs; all mutable output has its own roots.
    foreach ($item in Get-NoFollowTree $run) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Frozen run contains a link: $($item.FullName)" }
        $mutable = @('output','userdata') | Where-Object { $item.FullName -eq (Join-Path $run $_) -or $item.FullName.StartsWith((Join-Path $run $_)+'\',[StringComparison]::OrdinalIgnoreCase) }
        Add-OnlyAccountAce $item.FullName $sid $(if($mutable){0x1301bf}else{0x1200a9}) $false $(if($mutable -and $item.PSIsContainer){3}else{0})
    }
}
$credential = Import-Clixml -LiteralPath $credentialPath
if ($credential.UserName -ne "$env:COMPUTERNAME\DeltaVBench") { throw 'Credential identity mismatch.' }
$childAction = if ($Action -eq 'Probe') { 'ChildProbe' } else { 'ChildRun' }
if ($Action -eq 'Run') {
    $probe = Get-Content -Encoding UTF8 -LiteralPath (Join-Path $run 'output/isolation.json') -Raw | ConvertFrom-Json
    if (!$probe.passed -or $probe.sid -ne $identity.sid) { throw 'Native boot requires a passing process-isolation gate.' }
}
$exe = Join-Path $env:WINDIR 'System32/WindowsPowerShell/v1.0/powershell.exe'
$command = '"' + $exe + '" -NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path $run 'controller.ps1') + '" -Action ' + $childAction + ' -RunRoot "' + $run + '"'
$child = [CombatNativeProcess]::new('DeltaVBench',$env:COMPUTERNAME,$credential.Password,$exe,$command,$run)
try {
    $watch=[Diagnostics.Stopwatch]::StartNew()
    while (!$child.Wait(1000)) {
        if ($watch.Elapsed.TotalMinutes -gt 5) { throw "Child process timeout: $childAction" }
    }
    $code=$child.ExitCode
    Write-Json (Join-Path $run "output/$Action-process.json") @{processId=$child.Id; exitCode=$code; seconds=$watch.Elapsed.TotalSeconds; action=$Action}
} finally { $child.Dispose() }
if ($code -ne 0) { throw "$childAction failed with exit code $code; see isolated output." }
if ($Action -eq 'Probe' -and !(Test-Path -LiteralPath (Join-Path $run 'output/isolation.json'))) { throw 'Probe exited without its required report.' }
if ($Action -eq 'Run' -and !(Test-Path -LiteralPath (Join-Path $run 'output/checks.json'))) { throw 'Native process exited without its required boot report.' }
