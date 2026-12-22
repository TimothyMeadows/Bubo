using System.Text;
using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed partial class PerformanceService
{
    sealed record ExistingInstallation(string Target, string ModelId, string SourceRevision,
        FileIdentity[] Notices, DateTimeOffset TermsExpires, Action<CancellationToken> Verify);

    object RegisterInstallation(PerformanceRequest request, FileIdentity requestRef, bool execute, CancellationToken cancellation)
    {
        if (context.Pipeline != "LOCAL" || !context.HasExplicitMediaStateRoot)
            throw new InvalidOperationException("Performance registration requires explicit full-art LOCAL media policy.");
        if (execute && !context.AllowProvisioning)
            throw new InvalidOperationException("Recording a local installation requires explicit protected provisioning authority.");
        var selected = request.Registration!;
        var installation = selected.Backend switch
        {
            Audio2FaceRegressionBackend or Audio2FaceDiffusionBackend => ExistingSpeech(selected, cancellation),
            "gnm-head" or "gnm-prediction" => ExistingGnm(selected),
            _ => throw new InvalidOperationException("Select an explicit supported performance installation backend.")
        };

        void Fresh()
        {
            cancellation.ThrowIfCancellationRequested();
            context.ValidateFresh();
            if (installation.TermsExpires <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Performance installation terms expired during inventory verification.");
        }

        Fresh();
        installation.Verify(cancellation);
        Fresh();
        var inventory = new
        {
            selected.Backend, installation.Target, installation.ModelId, installation.SourceRevision,
            selected.Installation, selected.Terms, notices = installation.Notices, termsExpiresAt = installation.TermsExpires,
            closedBytesVerified = true, smokeTested = false, qualified = false
        };
        if (!execute)
            return new { operation = request.Operation, stage = "registration-plan", mode = "verify-existing-local", inventory };

        var folder = context.StateRoot + "/provider-registrations/" + selected.Backend + "/" + requestRef.Sha256;
        var destination = folder + "/receipt.json";
        if (File.Exists(workspace.Resolve(destination)))
            throw new InvalidOperationException("This exact performance registration has already been recorded.");
        Directory.CreateDirectory(workspace.ResolveWrite(folder));
        var pending = PerformanceJson.Write(workspace, folder + "/pending-" + Guid.NewGuid().ToString("N") + ".json", new
        {
            schemaVersion = "bubo-performance-provider-registration/v1", mode = "verify-existing-local", task = context.TaskId,
            request = requestRef, hostContextSha256 = context.ContextSha256, runtimeBuildSha256 = buildSha256,
            inventory, recordedAt = DateTimeOffset.UtcNow
        });
        Fresh();
        File.Move(workspace.Resolve(pending.Path), workspace.ResolveWrite(destination));
        return new { operation = request.Operation, stage = "installation-registered", mode = "verify-existing-local", inventory,
            receipt = new FileIdentity(destination, pending.Sha256) };
    }

    ExistingInstallation ExistingSpeech(PerformanceRegistrationRequest request, CancellationToken cancellation)
    {
        var (installation, terms) = ReadSpeechInstallation(request.Installation, request.Terms, request.Backend, cancellation);
        PerformanceJson.ValidatePath(installation.ToolRoot);
        var sdkPath = installation.ToolRoot + "/notices/sdk-license.txt";
        var modelPath = installation.ToolRoot + "/notices/model-license.txt";
        if (request.Notices is not { Length: 2 } notices || installation.Files is null
            || !notices.Any(notice => notice?.Path == sdkPath) || !notices.Any(notice => notice?.Path == modelPath))
            throw new InvalidOperationException("Audio2Face registration requires the exact SDK and model license notices from the selected installation.");
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var notice in notices)
        {
            PerformanceJson.ValidateIdentity(notice);
            if (!installation.Files.Contains(notice))
                throw new InvalidOperationException("Audio2Face registration notices must belong to the selected checked inventory.");
            if (notice.Path.Equals(installation.Model.Path, pathComparison) || notice.Path.Equals(installation.Worker.Path, pathComparison)
                || notice.Sha256 == installation.Model.Sha256 || notice.Sha256 == installation.Worker.Sha256)
                throw new InvalidOperationException("Audio2Face model and worker files cannot serve as license notices.");
        }
        if (notices[0].Sha256 == notices[1].Sha256)
            throw new InvalidOperationException("Audio2Face SDK and model license notices require distinct content.");
        return new ExistingInstallation(installation.Target, installation.ModelId, installation.SdkRevision, notices, terms.ExpiresAt,
            cancellation =>
            {
                speech.VerifyExistingInstallation(installation, cancellation);
                foreach (var notice in notices) VerifyNoticeText(notice);
            });
    }

    void VerifyNoticeText(FileIdentity notice)
    {
        const string error = "Audio2Face license notices must be bounded UTF-8 text matching the selected inventory.";
        using var stream = File.OpenRead(workspace.Resolve(notice.Path));
        if (stream.Length is < 1 or > 1_048_576) throw new InvalidOperationException(error);
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || PerformanceJson.Hash(bytes) != notice.Sha256) throw new InvalidOperationException(error);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException exception) { throw new InvalidOperationException(error, exception); }
        if (!text.Any(char.IsLetter) || text.Any(value => char.IsControl(value) && value is not ('\t' or '\r' or '\n')))
            throw new InvalidOperationException(error);
    }

    ExistingInstallation ExistingGnm(PerformanceRegistrationRequest request)
    {
        if (context.MediaStateRoot != GnmSharedState || request.Notices is not null)
            throw new InvalidOperationException("GNM registration uses the canonical shared state and installation-declared notices.");
        var (installation, terms) = ReadGnmInstallation(request.Backend, request.Installation, request.Terms);
        var operation = request.Backend == "gnm-head" ? "poses" : "capture";
        return new ExistingInstallation(installation.Target, installation.ModelId, installation.SourceRevision, [installation.Notices],
            terms.ExpiresAt, cancellation => gnm.VerifyExistingInstallation(installation, operation, cancellation));
    }
}
