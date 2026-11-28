using System.Globalization;
using StudyLock.Core.Models;

namespace StudyLock.Core.Study;

/// <summary>
/// 契约完成度判定。输入全部来自服务端自己的记录（答题日志 + 会话内卡片状态），
/// 从不采信界面自报的"已完成"。
/// </summary>
public static class ProgressCalculator
{
    public static StudyProgress Compute(
        ContractSpec contract,
        int masteredWords,
        int answered,
        int correct,
        int studiedSeconds)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var accuracy = answered > 0 ? (double)correct / answered : 0d;
        var safeStudied = Math.Max(0, studiedSeconds);

        if (contract.Target == ContractTarget.MasteryWords)
        {
            var needAnswers = Math.Max(contract.MinAnswersForAccuracy, 1);
            var complete =
                masteredWords >= contract.TargetWords &&
                answered >= needAnswers &&
                accuracy + 1e-9 >= contract.MinAccuracy;

            var wordPart = contract.TargetWords <= 0
                ? 0d
                : Math.Min(1d, (double)masteredWords / contract.TargetWords);
            var answerPart = Math.Min(1d, (double)answered / needAnswers);
            var accPart = contract.MinAccuracy <= 0
                ? 1d
                : Math.Min(1d, accuracy / contract.MinAccuracy);

            // 掌握度占大头；答题量与正确率作为门槛项参与进度条，避免"只刷一个词"看起来很快。
            var percent = complete ? 1d : Math.Min(0.99d, wordPart * 0.7d + answerPart * 0.15d + accPart * 0.15d);

            return new StudyProgress
            {
                Target = contract.Target,
                MasteredWords = masteredWords,
                TargetWords = contract.TargetWords,
                Answered = answered,
                Correct = correct,
                Accuracy = accuracy,
                StudiedSeconds = safeStudied,
                TargetSeconds = 0,
                Percent = percent,
                IsComplete = complete,
                Headline = $"已掌握 {masteredWords} / {contract.TargetWords} 词",
                Detail = $"正确率 {Pct(accuracy)}（要求 ≥ {Pct(contract.MinAccuracy)}）· 答题 {answered} 次 · 有效学习 {Describe(safeStudied)}",
            };
        }

        var targetSeconds = Math.Max(1, contract.EffectiveStudyMinutes * 60);
        var completeMinutes = safeStudied >= targetSeconds;
        var pct = completeMinutes ? 1d : Math.Min(0.99d, (double)safeStudied / targetSeconds);

        return new StudyProgress
        {
            Target = contract.Target,
            MasteredWords = masteredWords,
            TargetWords = contract.TargetWords,
            Answered = answered,
            Correct = correct,
            Accuracy = accuracy,
            StudiedSeconds = safeStudied,
            TargetSeconds = targetSeconds,
            Percent = pct,
            IsComplete = completeMinutes,
            Headline = $"有效学习 {Describe(safeStudied)} / {contract.EffectiveStudyMinutes} 分钟",
            Detail = $"正确率 {Pct(accuracy)} · 答题 {answered} 次",
        };
    }

    public static string Pct(double v) => (v * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";

    public static string Describe(int seconds)
    {
        if (seconds < 60)
        {
            return $"{seconds} 秒";
        }

        var m = seconds / 60;
        if (m < 60)
        {
            return $"{m} 分钟";
        }

        var h = m / 60;
        var rm = m % 60;
        return rm == 0 ? $"{h} 小时" : $"{h} 小时 {rm} 分";
    }

    public static string Clock(long totalSeconds)
    {
        var s = Math.Max(0, totalSeconds);
        var span = TimeSpan.FromSeconds(s);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";
    }
}