using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace IHLDota2Bot.Tests.TestSupport;

/// <summary>
/// Runs <see cref="Action"/> once, the first time a SaveChanges matches
/// <see cref="When"/> — either just before it writes (<see cref="Before"/>) or just
/// after it commits. Lets a test slot a competing write into the exact window a
/// race would hit in production. The action may itself call SaveChanges on another
/// context (it won't re-trigger: the interceptor disarms before running it).
/// </summary>
internal sealed class OneShotSaveInterceptor : SaveChangesInterceptor
{
    private int fired;

    public required Func<DbContext, bool> When { get; init; }
    public required Func<Task> Action { get; init; }
    public bool Before { get; init; } = true;

    public bool Fired => fired == 1;

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        if (Before)
            await MaybeFireAsync(eventData.Context);
        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default
    )
    {
        if (!Before)
            await MaybeFireAsync(eventData.Context);
        return result;
    }

    private async Task MaybeFireAsync(DbContext? context)
    {
        if (context is null || fired == 1 || !When(context))
            return;
        if (Interlocked.Exchange(ref fired, 1) == 1)
            return;
        await Action();
    }
}
