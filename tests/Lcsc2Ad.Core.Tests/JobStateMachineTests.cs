using Lcsc2Ad.Core.Jobs;

namespace Lcsc2Ad.Core.Tests;

public sealed class JobStateMachineTests
{
    [Fact]
    public void HappyPath_ReachesCompleted()
    {
        var machine = new JobStateMachine();
        machine.TransitionTo(JobState.Validated);
        machine.TransitionTo(JobState.Pending);
        machine.TransitionTo(JobState.Processing);
        machine.TransitionTo(JobState.Completed);
        Assert.Equal(JobState.Completed, machine.State);
    }

    [Fact]
    public void InvalidTransition_IsRejected()
    {
        var machine = new JobStateMachine();
        var exception = Assert.Throws<InvalidOperationException>(() => machine.TransitionTo(JobState.Completed));
        Assert.Contains("Created", exception.Message, StringComparison.Ordinal);
    }
}
