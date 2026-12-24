// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.SystemHost;

// Another System. It begins in one process and ends in another one, which knows about it from the file of DeploymentRecord.
internal sealed partial class DeploymentManager
{
    /// <summary>How long the required services of a new generation have until all of them are ready. PID 1 knows nothing about the reason when it has to wait longer.</summary>
    internal static readonly TimeSpan TargetTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long PID 1 has to end this System. All services stop before that.</summary>
    internal static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(60);

    private readonly string _generation;
    private readonly string _recordFolder;
    private readonly TaskCompletionSource _canBeReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DeploymentRecord _record;

    /// <summary>The end of the wait for the required services: why they are not ready, or <see langword="null"/>. It only exists while a new generation is on trial.</summary>
    private TaskCompletionSource<string?>? _target;

    /// <summary>
    /// Gets a task that ends when PID 1 may learn that this generation works: at once, or after the PC has confirmed it. Without the confirmation, it never ends, and PID 1 was asked for the
    /// previous generation. Nothing may send <c>ready</c> before, also not at the end of System. From any thread.
    /// </summary>
    internal Task CanBeReady => _canBeReady.Task;

    /// <summary>Goes on with the deployment that has started this System, or that this System has started before it ended. On the loop, after the target was started.</summary>
    internal void Start()
    {
        RecordedGeneration? generation = _record.Generation;
        if (generation?.Id != _generation && generation?.Previous != _generation && _storage.FindGenerationBeforeTrial(_generation) is { } previous)
        {
            // Without a record about it, no PC can confirm this generation. So it must not stay.
            _ = StartPreviousAsync(previous, "it is on trial, and does not know for which deployment");
            return;
        }
        if (generation is null)
        {
            _canBeReady.SetResult();
            return;
        }

        var deployment = new Deployment(generation.Number, DeploymentKind.Generation, generation.Id, generation.Owner) { Since = generation.Since };
        Add(deployment);

        // Also when PID 1 runs the new generation: the one before does not start any more, so to ask for it again would never end. And the rescue mode always runs the generation of the image.
        bool hasFailed = generation.Id != _generation || Refusal is not null || (generation.Stage == GenerationStage.GoingBack && _storage.IsConfirmed(_generation));
        if (hasFailed || generation.Stage is GenerationStage.Done or GenerationStage.Undone) _canBeReady.SetResult();
        if (generation.Stage is GenerationStage.Done or GenerationStage.Undone)
        {
            deployment.IsGoingBack = generation.Stage == GenerationStage.Undone;
            deployment.State.Value = deployment.State.Value with { Result = deployment.IsGoingBack ? DeploymentResult.Undone : DeploymentResult.Done, Step = ConfirmingStep, Error = generation.Error };
            return;
        }

        Enter(deployment, DeployErrorCodes.Busy);
        if (hasFailed)
        {
            string error = generation.Error ?? $"The generation '{generation.Id}' has crashed, or was not ready in time.";
            if (_generation != generation.Previous) error += $"\nPID 1 has started '{_generation}', and not '{generation.Previous}' from before.";
            SetStage(GenerationStage.Undone, error);
            _ = RunAsync(deployment, () => Task.FromResult<string?>(error));
        }
        else if (generation.Stage == GenerationStage.GoingBack)
        {
            // PID 1 has started this System again, before or after it got the message.
            _ = RunAsync(deployment, () => GoBackAsync(deployment, generation.Error!));
        }
        else
        {
            _target = new TaskCompletionSource<string?>();
            _ = RunAsync(deployment, () => TryGenerationAsync(deployment));
            CheckTrial();
        }
    }

    private async Task<string?> DeployGenerationAsync(Deployment deployment, DeploymentRequest request)
    {
        await _storage.InstallGenerationAsync(deployment.Target, _generation, request.Files, _machine.OpenFileAsync);
        SetStep(deployment, StartingStep);
        deployment.Since = Uptime;

        // The next System could not go on without it, and would tell PID 1 that it works although the PC does not reach it.
        WriteRecord(_record with { Generation = new RecordedGeneration(deployment.Number, deployment.Owner, deployment.Target, _generation, deployment.Since.Value, GenerationStage.Trial, null) });
        string error;
        try
        {
            await _machine.StartGenerationAsync(deployment.Target);
            await Task.Delay(EndTimeout, _time);
            error = $"PID 1 has not ended this System within {EndTimeout.TotalSeconds:0} seconds, so the new generation did not start.";
        }
        catch (Exception exception)
        {
            error = $"PID 1 cannot be asked for the new generation: {exception.Message}";
        }
        SetStage(GenerationStage.Undone, error);
        return error;
    }

    /// <summary>This System is the new generation.</summary>
    private async Task<string?> TryGenerationAsync(Deployment deployment)
    {
        SetStep(deployment, StartingStep);
        string? error = await WaitAsync(_target!.Task, TargetTimeout) ? await _target.Task : $"The services that its target requires were not ready after {TargetTimeout.TotalSeconds:0} seconds.";
        _target = null;
        if (error is null)
        {
            SetStep(deployment, ConfirmingStep);
            if (await WaitAsync(deployment.Confirmed.Task, GetConfirmTime(deployment)))
            {
                SetStage(GenerationStage.Done, null);
                _canBeReady.SetResult();
                return null;
            }
            error = NotConfirmed;
        }
        return await GoBackAsync(deployment, error);
    }

    private async Task<string?> GoBackAsync(Deployment deployment, string error)
    {
        deployment.IsGoingBack = true;
        SetStep(deployment, UndoingStep);
        SetStage(GenerationStage.GoingBack, error);
        await StartPreviousAsync(_record.Generation!.Previous, error);

        // The previous System tells the result. Until then nobody can deploy anything here.
        await Task.Delay(Timeout.InfiniteTimeSpan, _time);
        return error;
    }

    private async Task StartPreviousAsync(string previous, string error)
    {
        Log.Error($"The generation '{_generation}' ends, and '{previous}' returns: {error}");
        try
        {
            await _machine.StartGenerationAsync(previous);
        }
        catch (Exception exception)
        {
            // PID 1 never learns that this generation works, so it goes back by itself after its own time.
            Log.Error(exception, "PID 1 cannot be asked for the previous generation.");
        }
    }

    /// <summary>Looks at the required services while a new generation is on trial.</summary>
    private void CheckTrial()
    {
        if (_target is not { Task.IsCompleted: false } || _running is not { } deployment) return;
        TargetStatus target = _manager.GetTargetStatus();
        if (target.FailedService is { } service)
        {
            // Before this member returns: somebody else also sees the failure, and ends System.
            string error = $"Its target needs {service}, which does not start: {target.Reason}";
            SetStage(GenerationStage.GoingBack, error);
            _target.SetResult(error);
        }
        else if (target.IsReady)
        {
            deployment.ReadyAt = Uptime;
            _target.SetResult(null);
        }
    }

    private void SetStage(GenerationStage stage, string? error) => TryWriteRecord(_record with { Generation = _record.Generation! with { Stage = stage, Error = error } });

    private void WriteRecord(DeploymentRecord record)
    {
        record.Write(_recordFolder);
        _record = record;
    }

    /// <summary>Without the file, only the next System knows less. This one goes on.</summary>
    private void TryWriteRecord(DeploymentRecord record)
    {
        _record = record;
        try
        {
            record.Write(_recordFolder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"The next System will not know everything about deployment {record.LastNumber}: {exception.Message}");
        }
    }
}
