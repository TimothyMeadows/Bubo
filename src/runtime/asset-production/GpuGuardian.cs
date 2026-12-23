using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

namespace Hephaera.AssetProduction;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GpuGuardianJob(string SchemaVersion,string Id,string Root,string ContextPath,string ContextSha256,int ClientPid,
    long ClientStartIdentity,GpuProcessSpec Process);
public sealed record GpuGuardianOutcome(string SchemaVersion,string Id,string Status,bool NativeRetired,string? Error);

/// <summary>A short-lived process owns both the global lease and its native descendants.</summary>
public static class GpuGuardian
{
    const string Protocol="bubo-gpu-guardian/v1";
    const string DeferWave="defer-private-wave-inputs";
    const string AuthorityExpired="GPU launch authority expired";
    enum StopReason { None, Interrupted, AuthorityDeadline }
    static readonly JsonSerializerOptions Json=new() {PropertyNamingPolicy=JsonNamingPolicy.CamelCase,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,MaxDepth=32};

    public static Task Run(HostExecutionContext context, GpuProcessSpec spec, CancellationToken cancellation,
        Func<CancellationToken, Task>? beforeStart = null) =>
        RunCore(context, spec, cancellation, beforeStart, null);

    internal static Task<GpuGuardianOutcome> RunWithCooperativeStop(HostExecutionContext context, GpuProcessSpec spec,
        CancellationToken stopRequested, CancellationToken cancellation, Func<CancellationToken, Task>? beforeStart) =>
        RunCore(context, spec, cancellation, beforeStart, stopRequested);

    static async Task<GpuGuardianOutcome> RunCore(HostExecutionContext context, GpuProcessSpec spec,
        CancellationToken cancellation, Func<CancellationToken, Task>? beforeStart, CancellationToken? stopRequested)
    {
        cancellation.ThrowIfCancellationRequested();
        if (spec.CooperativeStop != stopRequested.HasValue)
            throw new InvalidOperationException("The GPU job and its cooperative stop control must opt in together.");
        stopRequested?.ThrowIfCancellationRequested();
        RequireParentWaveAuthority(context,spec,beforeStart);
        if(spec.ParentVerifiedWave is not null)
            spec=spec with {ReferenceLimits=CollectReferenceLimits(context)};
        var apphost=Apphost();
        var workspace=new Workspace(context.Root,context);
        var id=Guid.NewGuid().ToString("N");var state=context.StateRoot+"/gpu-guardian/"+id;
        var jobPath=state+"/job.json";
        using var self=Process.GetCurrentProcess();
        var job=new GpuGuardianJob(Protocol,id,context.Root,context.ContextPath,context.ContextSha256,self.Id,StartIdentity(self),spec);
        Validate(context,job,cancellation:cancellation);
        workspace.Save(jobPath,job);
        var jobSha=workspace.HashProjectFile(jobPath);
        var linux=OperatingSystem.IsLinux();
        if (!OperatingSystem.IsWindows() && !linux) throw new PlatformNotSupportedException("GPU guardian supports Windows and Linux only");
        var info=new ProcessStartInfo(linux?"/usr/bin/setsid":apphost) {WorkingDirectory=context.Root,UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        if(linux) info.ArgumentList.Add(apphost);
        foreach(var arg in new[]{"gpu-guardian","run","--api-version","2","--root",context.Root,"--host-context",context.ContextPath,"--job",jobPath,"--job-sha256",jobSha}) info.ArgumentList.Add(arg);
        if(spec.ParentVerifiedWave is not null)
        {
            info.ArgumentList.Add("--"+DeferWave);
            info.ArgumentList.Add("1");
        }
        using var process=Process.Start(info) ?? throw new InvalidOperationException("GPU guardian did not start");
        using var sending=new SemaphoreSlim(1,1);
        using var stopped=new CancellationTokenSource();
        var inputClosed=0;
        void CloseInput()
        {
            if(Interlocked.Exchange(ref inputClosed,1)!=0)return;
            try {process.StandardInput.BaseStream.Dispose();}
            catch(Exception e) when(e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
        async Task Send(string value)
        {
            await sending.WaitAsync(stopped.Token);
            try {if(Volatile.Read(ref inputClosed)!=0)throw new IOException("Guardian control input closed");await process.StandardInput.WriteLineAsync(value);await process.StandardInput.FlushAsync();}
            finally {sending.Release();}
        }
        var log=PumpBounded(process.StandardError,context.MaxLogBytes,CloseInput);
        async Task Heartbeat()
        {
            try {while(!stopped.IsCancellationRequested) {await Send("heartbeat "+id);await Task.Delay(2000,stopped.Token);}}
            catch (Exception e) when(e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
        }
        async Task<bool> SendCooperativeStop(CancellationToken requested)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = requested.Register(() => signal.TrySetResult());
            try
            {
                await signal.Task.WaitAsync(stopped.Token);
                await Send("stop " + id);
                return true;
            }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested) { return false; }
            catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
            {
                CloseInput();
                return false;
            }
        }
        var heartbeat=Heartbeat();
        var sentStop = Task.FromResult(false);
        var startSent = false;
        using var cancel=cancellation.Register(CloseInput);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(spec.MaximumWaitSeconds+spec.TimeoutSeconds+30));
        using var beforeLaunch = stopRequested is { } graceful
            ? CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, graceful)
            : null;
        var launchToken = beforeLaunch?.Token ?? deadline.Token;
        try
        {
            var ready=await ReadLine(process.StandardOutput,launchToken);
            var greeting=JsonSerializer.Deserialize<GpuGuardianOutcome>(ready,Json) ?? throw new InvalidOperationException("Missing guardian handshake");
            if(greeting.SchemaVersion!=Protocol || greeting.Id!=id || greeting.Status!="leased") throw new InvalidOperationException("GPU guardian refused ownership: "+greeting.Error);
            // The guardian has just checked the complete queued identity set under
            // its lease. Avoid repeating a multi-minute inventory in the bounded
            // start handshake; it rechecks the inputs after the callback as well.
            if(spec.ClosedToolRoot is null)Validate(context,job,validateInputs:false,cancellation:launchToken);
            else RequireCurrentAuthority(spec);
            if(beforeStart is not null)
            {
                using var callbackLimit = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(30, context.TimeoutSeconds)));
                using var callbackCancellation = CancellationTokenSource.CreateLinkedTokenSource(launchToken, callbackLimit.Token);
                var callback=Task.Run(()=>beforeStart(callbackCancellation.Token),callbackCancellation.Token);
                try { await callback.WaitAsync(callbackCancellation.Token); }
                catch (OperationCanceledException error) when (error.CancellationToken == callbackCancellation.Token
                    && callbackLimit.IsCancellationRequested)
                {
                    throw new TimeoutException("The GPU reservation callback exceeded its deadline.", error);
                }
                catch (OperationCanceledException error) when (error.CancellationToken == callbackCancellation.Token
                    && launchToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(launchToken);
                }
                finally
                {
                    callbackCancellation.Cancel();
                    _=callback.ContinueWith(t=>_ = t.Exception,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously);
                }
            }
            launchToken.ThrowIfCancellationRequested();
            RequireCurrentAuthority(spec);
            await Send("start "+id);
            startSent = true;
            if (stopRequested is { } requested) sentStop = SendCooperativeStop(requested);
            var text=await ReadLine(process.StandardOutput,deadline.Token);
            var outcome=JsonSerializer.Deserialize<GpuGuardianOutcome>(text,Json) ?? throw new InvalidOperationException("Missing guardian outcome");
            await process.WaitForExitAsync(deadline.Token);
            await log;
            var stoppedByRequest = outcome.Status is "canceled" or "stop-timeout" or "stopped-before-launch";
            if(outcome.SchemaVersion!=Protocol || outcome.Id!=id || !outcome.NativeRetired || process.ExitCode!=0
                || (outcome.Status!="succeeded" && !(stoppedByRequest && spec.CooperativeStop
                    && outcome.Error is null && await sentStop.WaitAsync(deadline.Token))))
                throw new InvalidOperationException("GPU batch failed: "+outcome.Error);
            deadline.Token.ThrowIfCancellationRequested();
            if (stoppedByRequest) RequireCurrentAuthority(spec);
            if (outcome.Status == "stopped-before-launch")
                stopRequested!.Value.ThrowIfCancellationRequested();
            return outcome;
        }
        catch (Exception failure)
        {
            // Closing control requests cleanup. Killing the guardian would release its
            // lease before it can retire native descendants, so never kill its tree.
            CloseInput();
            try {await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));}
            catch(TimeoutException) {throw new InvalidOperationException("Guardian cleanup is still pending; no automatic retry or GPU-idle claim. Inspect "+state);}
            if (!startSent && failure is OperationCanceledException interrupted && interrupted.CancellationToken == launchToken
                && !deadline.IsCancellationRequested && (spec.AuthorityExpiresAt is not { } expiry || expiry > DateTimeOffset.UtcNow))
                stopRequested?.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            stopped.Cancel();
            CloseInput();
            try {await heartbeat.WaitAsync(TimeSpan.FromSeconds(5));}catch(TimeoutException) {_=heartbeat.ContinueWith(t=>_ = t.Exception,TaskContinuationOptions.OnlyOnFaulted);}
            try { await sentStop.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { _ = sentStop.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); }
            if(process.HasExited)
                try {await log;}catch(Exception e) when(e is IOException or InvalidOperationException) { }
            else _=log.ContinueWith(t=>_ = t.Exception,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously);
        }
    }

    public static Task<int> Serve(string[] args) => Serve(args, File.OpenRead, TimeProvider.System);

    internal static async Task<int> Serve(string[] args, Func<string,Stream> openReference, TimeProvider authorityTime)
    {
        GpuGuardianJob? job=null;Workspace? workspace=null;string? state=null;var retired=true;IDisposable? lease=null;IDisposable? compatibility=null;
        using var cancel=new CancellationTokenSource();
        using var authorityDeadline=new CancellationTokenSource();
        using var cooperativeStop = new CancellationTokenSource();
        CancellationToken preLaunchToken = default;
        NativeProcess? runner = null;
        var stopReason=(int)StopReason.None;
        void Stop(StopReason reason)
        {
            // Keep the cause that canceled the owned operation, including when
            // retirement runs past the deadline after an earlier interruption.
            Interlocked.CompareExchange(ref stopReason,(int)reason,(int)StopReason.None);
            cancel.Cancel();
        }
        using var expiry=authorityDeadline.Token.Register(()=>Stop(StopReason.AuthorityDeadline));
        ConsoleCancelEventHandler signal=(_,e)=>{e.Cancel=true;Stop(StopReason.Interrupted);};Console.CancelKeyPress+=signal;
        try
        {
            var options=new Dictionary<string,string>(StringComparer.Ordinal);
            for(var i=0;i<args.Length;i+=2)
                if(i+1>=args.Length || !args[i].StartsWith("--",StringComparison.Ordinal) || !options.TryAdd(args[i][2..],args[i+1])) throw new InvalidOperationException("Invalid guardian options");
            var deferWave=options.Remove(DeferWave,out var waveMode);
            if(options.Count!=5 || options.GetValueOrDefault("api-version")!="2" || deferWave && waveMode!="1")
                throw new InvalidOperationException("Explicit guardian APIv2 and exact job arguments required");
            // Authenticate the exact bounded job before the first generic
            // context scan. Audio jobs retain the parent's metadata ceilings
            // and never pass the protected WAV body through this child.
            var verification=new HostExecutionContext.ReferenceVerification(1,openReference,
                reference=>deferWave && IsPrivateWave(reference))
            {
                OpenContextFile=deferWave?NativeFileCustody.OpenSingleLinkInput:null
            };
            var guard=new NativeFileCustody.WaveReferenceGuard();
            string? path=null;
            var context=HostExecutionContext.Load(options["root"],options["host-context"],verification,cancel.Token, admitted=>
            {
                var candidateWorkspace=new Workspace(admitted.Root,admitted);
                path=candidateWorkspace.Resolve(options["job"]);
                var relative=candidateWorkspace.Relative(path);
                var prefix=admitted.StateRoot+"/gpu-guardian/";
                const string suffix="/job.json";
                if(!relative.StartsWith(prefix,StringComparison.Ordinal) || !relative.EndsWith(suffix,StringComparison.Ordinal)
                    || relative.Length!=prefix.Length+32+suffix.Length)
                    throw new InvalidOperationException("Guardian job must use its canonical task state");
                var parsed=ReadJob(path,options["job-sha256"]);
                if(parsed.SchemaVersion!=Protocol || parsed.Root!=admitted.Root || parsed.ContextPath!=admitted.ContextPath
                    || parsed.ContextSha256!=admitted.ContextSha256 || parsed.Id.Length!=32 || !parsed.Id.All(char.IsAsciiHexDigit)
                    || relative!=prefix+parsed.Id+suffix)
                    throw new InvalidOperationException("Guardian job/context identity mismatch");
                Parent(parsed);
                if(deferWave!=(parsed.Process.ParentVerifiedWave is not null))
                    throw new InvalidOperationException("Guardian private WAV policy does not match the protected job");
                job=parsed;
                state=prefix+parsed.Id;
                workspace=candidateWorkspace;
                if(deferWave)
                    guard.PrivateWaves=NativeFileCustody.RegisteredPrivateWaves(admitted);
                var limits=AdmitReferenceLimits(admitted,parsed.Process);
                RequireCurrentAuthority(parsed.Process);
                if(parsed.Process.AuthorityExpiresAt is { } expires)
                {
                    var remaining=expires-DateTimeOffset.UtcNow;
                    if(remaining<=TimeSpan.Zero)throw new InvalidOperationException(AuthorityExpired);
                    if(remaining.TotalMilliseconds<uint.MaxValue-1)authorityDeadline.CancelAfter(remaining);
                }
                return verification with
                {
                    MaximumVerifiedBytes=reference=>limits.TryGetValue(reference,out var limit)?limit:null,
                    VerifyOpenedFile=deferWave?guard.Verify:null
                };
            });
            if(job is null || workspace is null || state is null || path is null)
                throw new InvalidOperationException("Missing authenticated guardian job");
            Validate(context,job,validateInputs:false,cancellation:cancel.Token);
            var start=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var control=Control(job,start,cooperativeStop,cancel.Token,()=>Stop(StopReason.Interrupted));
            lease=await GpuLease.Acquire(job.Process.MaximumWaitSeconds,cancel.Token);
            Parent(job);var reservedTool=Validate(context,job,cancellation:cancel.Token);
            if(workspace.HashFile(path)!=options["job-sha256"])throw new InvalidOperationException("Queued guardian job changed");
            compatibility=job.Process.CompatibilityLock is { } legacy?workspace.Lock(legacy):null;
            await Emit(new(Protocol,job.Id,"leased",true,null));
            await start.Task.WaitAsync(TimeSpan.FromSeconds(Math.Min(30,context.TimeoutSeconds)),cancel.Token);
            using var beforeLaunch = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, cooperativeStop.Token);
            preLaunchToken = beforeLaunch.Token;
            Parent(job);Validate(context,job,cancellation:preLaunchToken,reservedTool:reservedTool);
            if(workspace.HashFile(path)!=options["job-sha256"])throw new InvalidOperationException("Guardian job changed before launch");
            runner=new NativeProcess();
            var native=new HostNativeProcess(context,runner)
            {
                AuthorityExpiresAt=job.Process.AuthorityExpiresAt,
                AuthorityTime=authorityTime
            };
            beforeLaunch.Token.ThrowIfCancellationRequested();
            RequireCurrentAuthority(job.Process);
            retired=false;
            var disposition = NativeCooperativeDisposition.None;
            try
            {
                if (job.Process.CooperativeStop)
                    disposition = await native.RunWithCooperativeStop(job.Process, job.Id, cooperativeStop.Token, cancel.Token);
                else if(job.Process.MaximumPrivateBytes is { } memory)
                    await native.RunWithLimits(job.Process.Executable,job.Process.Arguments,job.Process.WorkingDirectory,job.Process.Log,job.Process.TimeoutSeconds,memory,cancel.Token,job.Process.MaximumLogBytes,job.Process.Environment);
                else
                    await native.Run(job.Process.Executable,job.Process.Arguments,job.Process.WorkingDirectory,job.Process.Log,job.Process.TimeoutSeconds,cancel.Token,job.Process.MaximumLogBytes,job.Process.Environment);
            }
            finally {retired=runner.LastRetirementConfirmed;}
            if (disposition != NativeCooperativeDisposition.None)
            {
                cancel.Token.ThrowIfCancellationRequested();
                RequireCurrentAuthority(job.Process);
            }
            var status = disposition switch
            {
                NativeCooperativeDisposition.Canceled => "canceled",
                NativeCooperativeDisposition.StopTimedOut => "stop-timeout",
                _ => "succeeded"
            };
            var result=new GpuGuardianOutcome(Protocol,job.Id,status,retired,null);
            SaveOutcome(workspace,state,result);
            try {await Emit(result);}catch(IOException) {workspace.Save(state+"/delivery-failure.json",new {schemaVersion=Protocol,error="Client result pipe closed after native retirement",nativeOutcome=status});}
            Stop(StopReason.Interrupted);
            return 0;
        }
        catch(Exception error)
        {
            if (job?.Process.CooperativeStop == true && workspace is not null && state is not null
                && preLaunchToken.CanBeCanceled && runner?.LastProcessStarted != true && retired
                && cooperativeStop.IsCancellationRequested && !cancel.IsCancellationRequested
                && error is OperationCanceledException interrupted
                && (interrupted.CancellationToken == preLaunchToken || interrupted.CancellationToken == cooperativeStop.Token))
            {
                try
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    RequireCurrentAuthority(job.Process);
                    var noLaunch = new GpuGuardianOutcome(Protocol, job.Id, "stopped-before-launch", true, null);
                    SaveOutcome(workspace, state, noLaunch);
                    await Emit(noLaunch);
                    return 0;
                }
                catch (Exception publication) when (publication is OperationCanceledException or IOException
                    or UnauthorizedAccessException or InvalidOperationException)
                {
                    error = publication;
                }
            }
            Stop(StopReason.Interrupted);
            var message=error is OperationCanceledException && Volatile.Read(ref stopReason)==(int)StopReason.AuthorityDeadline
                ? AuthorityExpired : error.Message;
            var result=new GpuGuardianOutcome(Protocol,job?.Id??"unknown","failed",retired,message);
            if(workspace is not null && state is not null)
                try {SaveOutcome(workspace,state,result);}catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            try {await Emit(result);}catch(IOException) { }
            if(!retired && lease is not null)
            {
                // Fail closed on an OS cleanup failure. An operator must reconcile
                // the owned native job/group; an uncertain guardian must not
                // announce idle hardware or permit another model to start.
                await Task.Delay(Timeout.InfiniteTimeSpan,CancellationToken.None);
            }
            return 1;
        }
        finally {compatibility?.Dispose();lease?.Dispose();Console.CancelKeyPress-=signal;}
    }

    static async Task Control(GpuGuardianJob job, TaskCompletionSource start, CancellationTokenSource cooperativeStop,
        CancellationToken cancellation, Action interrupt)
    {
        var messages=Channel.CreateBounded<string>(new BoundedChannelOptions(16) {SingleReader=true,SingleWriter=true});
        // Console.In performs synchronous reads even through ReadAsync. Isolate
        // the blocking reader so ownership, EOF and heartbeat watchdogs run.
        var reader=new Thread(()=>
        {
            try
            {
                using var input=new StreamReader(Console.OpenStandardInput(),new UTF8Encoding(false,true));
                while(true)
                {
                    var text=new StringBuilder();int c;
                    while((c=input.Read())!=-1 && c!='\n') {if(text.Length>=128)throw new IOException("Control line exceeds128bytes");text.Append((char)c);}
                    if(c==-1)throw new IOException("Client control pipe closed");
                    if(!messages.Writer.TryWrite(text.ToString().TrimEnd('\r')))throw new IOException("Control queue exceeded its bound");
                }
            }
            catch(Exception e) {messages.Writer.TryComplete(e);}
        }) {IsBackground=true,Name="Bubo guardian control reader"};
        reader.Start();
        try
        {
            while(!cancellation.IsCancellationRequested)
            {
                var line=await messages.Reader.ReadAsync(cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(15),cancellation);
                Parent(job);
                if(line=="start "+job.Id)start.TrySetResult();
                else if (line == "stop " + job.Id && job.Process.CooperativeStop && start.Task.IsCompletedSuccessfully
                    && !cooperativeStop.IsCancellationRequested)
                    cooperativeStop.Cancel();
                else if(line!="heartbeat "+job.Id)throw new InvalidOperationException("Unknown guardian control message");
            }
        }
        catch(Exception) {interrupt();}
    }

    static void SaveOutcome(Workspace workspace,string state,GpuGuardianOutcome value)
    {
        var path=workspace.ResolveWrite(state+"/result.json");
        using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read);
        JsonSerializer.Serialize(output,value,Json);output.Flush(true);
    }

    static GpuGuardianJob ReadJob(string path,string expected)
    {
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        var length=input.Length;
        if(length is <2 or >16777216)throw new InvalidOperationException("Guardian job must contain2bytes..16MiB");
        var snapshot=new byte[checked((int)length)];input.ReadExactly(snapshot);
        if(input.ReadByte()!=-1)throw new InvalidOperationException("Guardian job changed while reading");
        if(Convert.ToHexStringLower(SHA256.HashData(snapshot))!=expected)throw new InvalidOperationException("Guardian job hash changed");
        return JsonSerializer.Deserialize<GpuGuardianJob>(snapshot,Json) ?? throw new InvalidOperationException("Missing guardian job");
    }

    static GpuReferenceLimit[] CollectReferenceLimits(HostExecutionContext context)=>
        context.References.Where(reference=>!IsPrivateWave(reference))
            .Select(reference=>new GpuReferenceLimit(reference.Path,reference.Kind,reference.Sha256,
                context.RegisteredReferenceByteLimit(reference.Path,reference.Kind,reference.Sha256,long.MaxValue)))
            .Where(limit=>limit.MaximumBytes!=long.MaxValue).ToArray();

    static Dictionary<Bubo.Host.HostFileReference,long> AdmitReferenceLimits(HostExecutionContext context,GpuProcessSpec spec)
    {
        var limits=spec.ReferenceLimits??[];
        if(limits.Length>4096 || spec.ParentVerifiedWave is null && (limits.Length!=0
            || spec.AuthorityExpiresAt is not null && spec.ClosedToolRoot is null))
            throw new InvalidOperationException("Unexpected guardian reference limits");
        var registered=context.References.ToHashSet();
        var result=new Dictionary<Bubo.Host.HostFileReference,long>();
        foreach(var limit in limits)
        {
            var reference=new Bubo.Host.HostFileReference(limit.Path,limit.Sha256,limit.Kind);
            if(limit.MaximumBytes<=0 || !registered.Contains(reference) || IsPrivateWave(reference)
                || !result.TryAdd(reference,limit.MaximumBytes))
                throw new InvalidOperationException("Guardian metadata limit does not match an exact registered reference");
        }
        return result;
    }

    static void RequireCurrentAuthority(GpuProcessSpec spec)
    {
        if(spec.AuthorityExpiresAt is { } expires && expires<=DateTimeOffset.UtcNow)
            throw new InvalidOperationException(AuthorityExpired);
    }

    internal static void RequireParentWaveAuthority(HostExecutionContext context,GpuProcessSpec spec,Func<CancellationToken,Task>? beforeStart)
    {
        if(spec.ParentVerifiedWave is null)return;
        if(beforeStart is null)throw new InvalidOperationException("Parent-owned WAV verification requires a reservation callback");
        ValidateWaveIdentity(context,spec);
    }

    static bool IsWavePath(string path)=>path.EndsWith(".wav",StringComparison.OrdinalIgnoreCase);
    static bool IsPrivateWave(Bubo.Host.HostFileReference reference)=>reference.Kind=="input" && IsWavePath(reference.Path);

    static void ValidateWaveIdentity(HostExecutionContext context,GpuProcessSpec spec)
    {
        if(spec.ParentVerifiedWave is not { } wave)return;
        var declared=spec.Inputs??[];
        if(declared.Count>65536)throw new InvalidOperationException("GPU input identity set exceeds its bound");
        var pathComparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        var privateWaves=NativeFileCustody.RegisteredPrivateWaves(context).ToHashSet(pathComparer);
        if(!IsWavePath(wave.Path) || declared.Any(file=>privateWaves.Contains(Path.GetFullPath(file.Path,context.Root))))
            throw new InvalidOperationException("Private WAV files cannot be ordinary guardian inputs");
        context.RequireDeferredReference(wave.Path,"input",wave.Sha256);
    }

    static ClosedToolInventory.Observation? Validate(HostExecutionContext context,GpuGuardianJob job,bool validateInputs=true,
        CancellationToken cancellation=default,ClosedToolInventory.Observation? reservedTool=null)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidateWaveIdentity(context,job.Process);
        RequireCurrentAuthority(job.Process);
        context.ValidateFresh(cancellation);
        if(context.InspectionOnly)throw new InvalidOperationException("Read-only inspection cannot claim GPU production ownership");
        var spec=job.Process;
        context.EnsureToolAllowed(spec.Executable);
        if(!Path.GetFullPath(spec.WorkingDirectory).Equals(context.Root,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)) context.EnsureWriteAllowed(spec.WorkingDirectory);
        context.EnsureWriteAllowed(spec.Log);
        if(spec.TimeoutSeconds is <1 or >86400 || spec.TimeoutSeconds>context.TimeoutSeconds || spec.MaximumLogBytes is <1024 or >1073741824 || spec.MaximumLogBytes>context.MaxLogBytes
            || spec.MaximumPrivateBytes is <=0 || context.MaxPrivateBytes is { } maximum && spec.MaximumPrivateBytes>maximum
            || spec.MaximumWaitSeconds<1 || spec.MaximumWaitSeconds>Math.Min(86400,context.TimeoutSeconds)) throw new InvalidOperationException("GPU job exceeds host budgets");
        if(spec.Arguments is null || spec.Arguments.Length>4096 || spec.Arguments.Any(x=>x is null || x.Length>32768 || x.Contains('\0')))throw new InvalidOperationException("Unbounded GPU arguments");
        if(spec.CompatibilityLock is { } legacy)context.EnsureWriteAllowed(legacy);
        if(spec.Inputs is {Count:>65536})throw new InvalidOperationException("GPU input identity set exceeds its bound");
        if(!validateInputs)return null;
        var comparison=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        var closed=VerifyClosedToolInputs(context,spec,cancellation,reservedTool);
        var bounded=(spec.ReferenceLimits??[]).ToDictionary(item=>Path.GetFullPath(item.Path,context.Root),comparison);
        var privateWaves=spec.ParentVerifiedWave is null?[]:NativeFileCustody.RegisteredPrivateWaves(context);
        var custody=new NativeFileCustody.WaveReferenceGuard { PrivateWaves=privateWaves };
        foreach(var file in spec.Inputs??[])
        {
            cancellation.ThrowIfCancellationRequested();
            if(closed?.Entries.Contains(file)==true)continue;
            if(bounded.TryGetValue(Path.GetFullPath(file.Path,context.Root),out var limit))
            {
                context.VerifyBoundedReference(limit.Path,limit.Kind,file.Sha256,limit.MaximumBytes,cancellation);
                continue;
            }
            if(file.Sha256.Length!=64 || !file.Sha256.All(char.IsAsciiHexDigit) || InputHash(context,file.Path,custody)!=file.Sha256)
                throw new InvalidOperationException("GPU input changed while waiting for ownership");
        }
        cancellation.ThrowIfCancellationRequested();
        RequireCurrentAuthority(spec);
        return closed?.Inventory;
    }

    internal sealed record ClosedToolInputs(HashSet<GpuInputIdentity> Entries, ClosedToolInventory.Observation Inventory);

    internal static ClosedToolInputs? VerifyClosedToolInputs(HostExecutionContext context,GpuProcessSpec spec,
        CancellationToken cancellation,ClosedToolInventory.Observation? reservedTool=null)
    {
        if(spec.ClosedToolRoot is not { } root)return null;
        var workspace=new Workspace(context.Root,context);
        var fullRoot=workspace.Resolve(root);
        var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
        bool Inside(string file,string folder)=>file.StartsWith(folder+Path.DirectorySeparatorChar,comparison);
        if(spec.ParentVerifiedWave is not null || !context.ToolRoots.Any(tool=>
        {
            var folder=workspace.Resolve(tool);
            return fullRoot.Equals(folder,comparison) || Inside(fullRoot,folder);
        }) || !Inside(Path.GetFullPath(spec.Executable),fullRoot))
            throw new InvalidOperationException("A closed GPU tool inventory must bind its registered executable and declared tool root");
        var entries=(spec.Inputs??[]).Where(file=>Inside(Path.GetFullPath(file.Path,context.Root),fullRoot)).ToArray();
        var inventory=ClosedToolInventory.Verify(workspace,root,entries,cancellation,reservedTool);
        return new(entries.ToHashSet(),inventory);
    }

    static string InputHash(HostExecutionContext context,string path,NativeFileCustody.WaveReferenceGuard custody)
    {
        var full=Path.GetFullPath(path,context.Root);
        var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
        bool Within(string child,string root)=>child.Equals(Path.TrimEndingDirectorySeparator(root),comparison)
            || child.StartsWith(Path.TrimEndingDirectorySeparator(root)+Path.DirectorySeparatorChar,comparison);
        if(Within(full,context.Root))return CheckedHash(context.ResolveReadPath(path));
        var bundle=Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        if(Within(full,bundle))
        {
            // Fixed runtime resources live beside this exact built apphost,
            // outside a caller's project. No sibling-source search is allowed.
            var resources=new Workspace(bundle);
            return CheckedHash(resources.Resolve(Path.GetRelativePath(bundle,full)));
        }
        return !custody.HasWaves?context.HashToolFile(full):context.HashToolFile(full,
            file=>NativeFileCustody.OpenDistinctDependency(file,custody));

        string CheckedHash(string file)
        {
            if(!custody.HasWaves)return Workspace.Hash(file);
            using var stream=NativeFileCustody.OpenDistinctDependency(file,custody);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
    }

    static string Apphost()
    {
        var path=Environment.ProcessPath ?? throw new InvalidOperationException("An explicit built apphost is required");
        if(Path.GetFileNameWithoutExtension(path).Equals("dotnet",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("GPU execution requires the built apphost; do not invoke the DLL through dotnet");
        return Path.GetFullPath(path);
    }
    static void Parent(GpuGuardianJob job)
    {
        if(ParentPid()!=job.ClientPid)throw new InvalidOperationException("Guardian must be a direct child of its bound Bubo apphost");
        using var parent=Process.GetProcessById(job.ClientPid);
        var image=parent.MainModule?.FileName ?? throw new InvalidOperationException("Client image unavailable");
        if(parent.HasExited || StartIdentity(parent)!=job.ClientStartIdentity || !Path.GetFullPath(image).Equals(Apphost(),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
            throw new InvalidOperationException("Guardian client identity changed or is not the same built apphost");
    }
    static long StartIdentity(Process process)
    {
        if(!OperatingSystem.IsLinux())return process.StartTime.ToUniversalTime().Ticks;
        // Linux Process.StartTime uses a boot-time estimate cached separately by
        // each .NET process. Bind the kernel start counter, not derived UTC time.
        var stat=File.ReadAllText("/proc/"+process.Id+"/stat");
        var end=stat.LastIndexOf(')');
        var fields=end>=0?stat[(end+1)..].Split(' ',StringSplitOptions.RemoveEmptyEntries):[];
        if(fields.Length<=19 || !long.TryParse(fields[19],System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var start) || start<=0)
            throw new InvalidOperationException("Cannot verify guardian client kernel start identity");
        return start;
    }
    static async Task Emit(GpuGuardianOutcome value)=>await Console.Out.WriteLineAsync(JsonSerializer.Serialize(value,Json));
    static async Task<string> ReadLine(TextReader input,CancellationToken cancellation)
    {
        var buffer=new char[1];var text=new StringBuilder();
        while(true)
        {
            var count=await input.ReadAsync(buffer.AsMemory(),cancellation);
            if(count==0)throw new IOException("Guardian control/result pipe closed");
            if(buffer[0]=='\n')return text.ToString().TrimEnd('\r');
            if(text.Length>=65536)throw new InvalidOperationException("Guardian control/result line exceeds64KiB");
            text.Append(buffer[0]);
        }
    }
    static async Task PumpBounded(StreamReader input,long maximum,Action overflow)
    {
        var buffer=new char[4096];long bytes=0;int count;
        while((count=await input.ReadAsync(buffer))>0)
        {
            bytes+=Encoding.UTF8.GetByteCount(buffer.AsSpan(0,count));
            if(bytes>maximum){overflow();throw new InvalidOperationException("Guardian log budget exceeded");}
            await Console.Error.WriteAsync(buffer.AsMemory(0,count));
        }
    }
    static int ParentPid()
    {
        if(OperatingSystem.IsLinux())
        {
            var stat=File.ReadAllText("/proc/self/stat");return int.Parse(stat[(stat.LastIndexOf(')')+2)..].Split(' ')[1],System.Globalization.CultureInfo.InvariantCulture);
        }
        if(OperatingSystem.IsWindows())
        {
            using var self=Process.GetCurrentProcess();var info=new BasicInformation();
            if(NtQueryInformationProcess(self.Handle,0,ref info,Marshal.SizeOf<BasicInformation>(),out _)!=0)throw new InvalidOperationException("Cannot verify guardian parent");
            return checked((int)info.Parent);
        }
        throw new PlatformNotSupportedException("Guardian parent identity unsupported");
    }
    [StructLayout(LayoutKind.Sequential)]struct BasicInformation {public nint ExitStatus,Peb,Affinity,Priority,Id,Parent;}
    [DllImport("ntdll.dll")]static extern int NtQueryInformationProcess(nint handle,int kind,ref BasicInformation info,int size,out int returned);
}
