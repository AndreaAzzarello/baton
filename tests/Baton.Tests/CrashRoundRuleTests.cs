namespace Baton.Tests;

/// <summary>
/// How <see cref="CrashRecoveryTests"/> counts its rounds, as a pure rule (no process, no file, no clock): a round whose kill came after the
/// download ended is not a proof and is made again, up to a number of attempts; the test needs a minimum of rounds that really killed a
/// download in progress, and says so when it does not get them.
/// </summary>
internal static class RoundRule
{
    public enum Attempt { InProgress, EndedBeforeTheKill }

    public readonly record struct Tally(int Proofs, int LateKills);

    /// <summary>Per round, its attempts in order: the first with the download still running is the proof and ends the round; attempts after the allowed ones are not made.</summary>
    public static Tally Count(IEnumerable<IReadOnlyList<Attempt>> rounds, int attemptsPerRound)
    {
        int proofs = 0, late = 0;
        foreach (var attempts in rounds)
            foreach (var attempt in attempts.Take(attemptsPerRound))
            {
                if (attempt == Attempt.InProgress)
                {
                    proofs++;
                    break;
                }
                late++;
            }
        return new Tally(proofs, late);
    }

    /// <summary>Null when enough rounds had a part file at the kill, else the message that fails the test.</summary>
    public static string? Failure(Tally tally, int rounds, int minProofRounds) =>
        tally.Proofs >= minProofRounds
            ? null
            : $"only {tally.Proofs} of {rounds} rounds had a part file at the kill ({tally.LateKills} kills came after the download ended): the test proves nothing about a kill in the middle of a download (needed {minProofRounds}); the PC is too slow for the served file";
}

public sealed class CrashRoundRuleTests
{
    private const RoundRule.Attempt Live = RoundRule.Attempt.InProgress;
    private const RoundRule.Attempt Late = RoundRule.Attempt.EndedBeforeTheKill;

    [Fact]
    public void ALateKill_IsNotAProof_AndTheRoundIsMadeAgain()
    {
        var tally = RoundRule.Count([[Late, Live], [Live], [Live]], attemptsPerRound: 3);
        Assert.Equal(new RoundRule.Tally(Proofs: 3, LateKills: 1), tally);
    }

    [Fact]
    public void ARoundWhoseEveryAttemptIsLate_GivesNoProof_AndStopsAtTheAllowedAttempts()
    {
        // Three attempts allowed: the fourth (a proof) is never made, so it does not count.
        var tally = RoundRule.Count([[Late, Late, Late, Live]], attemptsPerRound: 3);
        Assert.Equal(new RoundRule.Tally(Proofs: 0, LateKills: 3), tally);
    }

    [Fact]
    public void TooFewProofRounds_FailWithAClearMessage()
    {
        var tally = RoundRule.Count([[Late], [Late]], attemptsPerRound: 1);
        var message = RoundRule.Failure(tally, rounds: 2, minProofRounds: 1);
        Assert.NotNull(message);
        Assert.Contains("only 0 of 2 rounds had a part file at the kill (2 kills came after the download ended)", message);
        Assert.Contains("had a part file at the kill", message);
        Assert.Contains("the test proves nothing", message);
    }

    [Fact]
    public void TheMinimum_IsReachedExactly_AndFailsOneBelow()
    {
        // 20 rounds, 15 needed: 15 proofs pass, 14 do not.
        List<IReadOnlyList<RoundRule.Attempt>> Rounds(int proofs) =>
            [.. Enumerable.Range(0, 20).Select(i => (IReadOnlyList<RoundRule.Attempt>)(i < proofs ? [Live] : [Late, Late, Late]))];

        Assert.Null(RoundRule.Failure(RoundRule.Count(Rounds(15), 3), rounds: 20, minProofRounds: 15));
        Assert.NotNull(RoundRule.Failure(RoundRule.Count(Rounds(14), 3), rounds: 20, minProofRounds: 15));
    }
}
