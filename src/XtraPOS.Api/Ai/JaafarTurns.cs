using System.Collections.Concurrent;

namespace XtraPOS.Api.Ai;

/// <summary>جواب يُحضَّر الآن. الشاشة تسأل عنه كل ثانية ونصف، فلا ينقطع الطلب عند 60 ثانية في الموقع.</summary>
public sealed class JaafarTurn(Guid userId, Guid conversationId)
{
    public Guid Id { get; } = Guid.NewGuid();
    public Guid UserId { get; } = userId;
    public Guid ConversationId { get; } = conversationId;
    public DateTime StartedAt { get; } = DateTime.UtcNow;

    private volatile string step = "أفكر…";
    private volatile JaafarOutcome? outcome;

    public string Step { get => step; set => step = value; }

    /// <summary>null = ما زال يعمل.</summary>
    public JaafarOutcome? Outcome { get => outcome; set => outcome = value; }
}

/// <summary>إما رسالة محفوظة أو نص خطأ.</summary>
public sealed record JaafarOutcome(JaafarMessage? Message, string? Error, IReadOnlyList<JaafarCommand>? Commands = null);

/// <summary>في ذاكرة الخادم فقط: إن أُعيد تشغيله أثناء جواب، يبقى سؤال المدير محفوظاً ويظهر له زر «حاول مرة ثانية».</summary>
public sealed class JaafarTurns
{
    public static readonly TimeSpan Keep = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<Guid, JaafarTurn> turns = new();
    private readonly object starting = new();

    /// <summary>جواب واحد في كل مرة لكل مدير؛ null إذا كان جوابه السابق ما زال يُحضَّر.</summary>
    public JaafarTurn? TryStart(Guid userId, Guid conversationId)
    {
        lock (starting)
        {
            foreach (var old in turns.Values.Where(turn => DateTime.UtcNow - turn.StartedAt > Keep)) turns.TryRemove(old.Id, out _);
            if (Running(userId) is not null) return null;
            var turn = new JaafarTurn(userId, conversationId);
            turns[turn.Id] = turn;
            return turn;
        }
    }

    public JaafarTurn? Running(Guid userId) => turns.Values.FirstOrDefault(turn => turn.UserId == userId && turn.Outcome is null);

    public JaafarTurn? Find(Guid id, Guid userId) => turns.TryGetValue(id, out var turn) && turn.UserId == userId ? turn : null;
}
