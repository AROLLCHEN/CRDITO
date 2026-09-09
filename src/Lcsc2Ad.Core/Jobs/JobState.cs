namespace Lcsc2Ad.Core.Jobs;

public enum JobState
{
    Created,
    Validated,
    Pending,
    Processing,
    Completed,
    Failed,
    Cancelled
}

public sealed class JobStateMachine(JobState initialState = JobState.Created)
{
    private static readonly IReadOnlyDictionary<JobState, JobState[]> AllowedTransitions =
        new Dictionary<JobState, JobState[]>
        {
            [JobState.Created] = [JobState.Validated, JobState.Cancelled, JobState.Failed],
            [JobState.Validated] = [JobState.Pending, JobState.Cancelled, JobState.Failed],
            [JobState.Pending] = [JobState.Processing, JobState.Cancelled, JobState.Failed],
            [JobState.Processing] = [JobState.Completed, JobState.Failed],
            [JobState.Completed] = [],
            [JobState.Failed] = [],
            [JobState.Cancelled] = []
        };

    public JobState State { get; private set; } = initialState;

    public bool CanTransitionTo(JobState next) => AllowedTransitions[State].Contains(next);

    public void TransitionTo(JobState next)
    {
        if (!CanTransitionTo(next))
        {
            throw new InvalidOperationException($"不允许从 {State} 转换到 {next}。");
        }

        State = next;
    }
}
