using StudyLock.Core.Import;
using StudyLock.Engine.Storage;

namespace StudyLock.Engine.Guard;

/// <summary>
/// 随应用提供的 COCA 词库，以及旧版使用的示例词库。
/// </summary>
public static class BuiltInDeck
{
    public const string Id = "cet6-builtin";

    internal const string Cet4Id = "builtin-cet4-coca";
    internal const string Cet6Id = "builtin-cet6-coca";
    internal const string ToeflIeltsId = "builtin-toefl-ielts-coca";

    private static readonly Lazy<DeckRecord[]> Bundled = new(() =>
    [
        LoadRankedDeck(Cet4Id, "四级词汇", "CET4", "coca-1-5000.txt"),
        LoadRankedDeck(Cet6Id, "六级词汇", "CET6", "coca-1-7000.txt"),
        LoadRankedDeck(ToeflIeltsId, "托福雅思词汇", "TOEFL/IELTS", "coca-1-10000.txt"),
    ]);

    internal static IReadOnlyList<DeckRecord> Catalog => Bundled.Value;

    internal static bool HasCatalogId(string id) => id is Cet4Id or Cet6Id or ToeflIeltsId;

    private static DeckRecord LoadRankedDeck(string id, string name, string level, string fileName)
    {
        var resource = $"StudyLock.Engine.Guard.Vocabulary.{fileName}";
        using var stream = typeof(BuiltInDeck).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"缺少内置词库资源 {fileName}。");
        using var reader = new StreamReader(stream);
        var imported = VocabImporter.ImportText(reader.ReadToEnd(), fileName);
        if (imported.HasErrors || imported.Cards.Count == 0)
        {
            throw new InvalidDataException($"内置词库「{name}」读取失败：{imported.Summary()}。");
        }

        foreach (var card in imported.Cards)
        {
            card.Level = level;
        }

        return new DeckRecord { Id = id, Name = name, Cards = imported.Cards, IsBuiltIn = true };
    }

    public const string Name = "内置示例词库（CET-6 高频 64 词）";

    public const string Csv = """
word,phonetic,meaning,example,example_zh,level
abandon,/əˈbændən/,v. 放弃；抛弃,They had to abandon the plan because of the storm.,暴风雨迫使他们放弃了这个计划。,CET6
abstract,/ˈæbstrækt/,adj. 抽象的；n. 摘要,The concept is too abstract for beginners.,这个概念对初学者来说太抽象了。,CET6
accelerate,/əkˈseləreɪt/,v. 加速；促进,The car accelerated smoothly onto the highway.,汽车平稳加速驶上高速公路。,CET6
accumulate,/əˈkjuːmjəleɪt/,v. 积累；积聚,Dust had accumulated on the shelves for years.,灰尘在架子上积了好几年。,CET6
adequate,/ˈædɪkwət/,adj. 足够的；适当的,The room was adequate for a small meeting.,这个房间开小会足够了。,CET6
advocate,/ˈædvəkeɪt/,v. 提倡；n. 拥护者,She advocates a healthier lifestyle.,她提倡更健康的生活方式。,CET6
aggressive,/əˈɡresɪv/,adj. 好斗的；积极进取的,He is aggressive in pursuing his goals.,他追求目标时非常有闯劲。,CET6
alter,/ˈɔːltə(r)/,v. 改变；修改,The policy was altered after the review.,政策在审查之后被修改了。,CET6
ambiguous,/æmˈbɪɡjuəs/,adj. 模棱两可的,The instructions were ambiguous and confusing.,说明含糊不清，让人费解。,CET6
anticipate,/ænˈtɪsɪpeɪt/,v. 预料；期待,We anticipate a busy season ahead.,我们预计接下来会是旺季。,CET6
apparent,/əˈpærənt/,adj. 明显的；表面上的,It was apparent that she was unhappy.,很明显她不开心。,CET6
arbitrary,/ˈɑːbɪtrəri/,adj. 武断的；任意的,The decision seemed arbitrary and unfair.,这个决定显得武断又不公平。,CET6
assume,/əˈsjuːm/,v. 假定；承担,We assume the data is correct.,我们假定数据是正确的。,CET6
attribute,/əˈtrɪbjuːt/,v. 把……归因于；n. 属性,She attributes her success to hard work.,她把成功归因于努力。,CET6
bias,/ˈbaɪəs/,n. 偏见；v. 使有偏见,The report showed a clear bias.,这份报告带有明显的偏见。,CET6
capable,/ˈkeɪpəbl/,adj. 有能力的,She is capable of handling the project alone.,她有能力独自处理这个项目。,CET6
coherent,/kəʊˈhɪərənt/,adj. 连贯的；条理清楚的,He gave a coherent explanation of the issue.,他对问题做了条理清楚的解释。,CET6
compensate,/ˈkɒmpenseɪt/,v. 补偿；抵消,Nothing can compensate for the lost time.,失去的时间无法弥补。,CET6
comprehensive,/ˌkɒmprɪˈhensɪv/,adj. 全面的；综合的,The book offers a comprehensive overview.,这本书提供了全面的概览。,CET6
conceive,/kənˈsiːv/,v. 构想；设想,It is hard to conceive of a world without books.,很难想象一个没有书的世界。,CET6
consecutive,/kənˈsekjətɪv/,adj. 连续的,It rained for three consecutive days.,连续下了三天雨。,CET6
constrain,/kənˈstreɪn/,v. 限制；约束,Budget limits constrained our choices.,预算限制约束了我们的选择。,CET6
contradict,/ˌkɒntrəˈdɪkt/,v. 反驳；与……矛盾,The results contradict the earlier findings.,结果与早先的发现相矛盾。,CET6
conventional,/kənˈvenʃənl/,adj. 传统的；常规的,He chose a conventional approach.,他选择了常规做法。,CET6
crucial,/ˈkruːʃl/,adj. 关键的；至关重要的,Timing is crucial in this experiment.,在这个实验里时机至关重要。,CET6
declare,/dɪˈkleə(r)/,v. 宣布；声明,The government declared a state of emergency.,政府宣布进入紧急状态。,CET6
dedicate,/ˈdedɪkeɪt/,v. 致力于；献身,She dedicated her life to education.,她把一生献给了教育。,CET6
deficiency,/dɪˈfɪʃnsi/,n. 缺乏；缺陷,The test revealed an iron deficiency.,检查发现缺铁。,CET6
demonstrate,/ˈdemənstreɪt/,v. 证明；演示,The study demonstrates a clear link.,这项研究证明了明确的联系。,CET6
derive,/dɪˈraɪv/,v. 源自；获得,The word derives from Latin.,这个词源自拉丁语。,CET6
diminish,/dɪˈmɪnɪʃ/,v. 减少；削弱,His influence diminished over time.,他的影响力随着时间减弱。,CET6
distinct,/dɪˈstɪŋkt/,adj. 截然不同的；清楚的,There are two distinct groups here.,这里有两个截然不同的群体。,CET6
distribute,/dɪˈstrɪbjuːt/,v. 分发；分布,Water is distributed through pipes.,水通过管道输送。,CET6
dominate,/ˈdɒmɪneɪt/,v. 支配；占主导,One company dominates the market.,一家公司主导着市场。,CET6
elaborate,/ɪˈlæbərət/,adj. 精心制作的；v. 详细说明,She gave an elaborate explanation.,她做了详尽的解释。,CET6
eliminate,/ɪˈlɪmɪneɪt/,v. 消除；淘汰,We must eliminate waste in the process.,我们必须消除流程中的浪费。,CET6
emerge,/iˈmɜːdʒ/,v. 出现；浮现,New evidence emerged during the trial.,审判中出现了新证据。,CET6
emphasize,/ˈemfəsaɪz/,v. 强调,The teacher emphasized the importance of practice.,老师强调了练习的重要性。,CET6
enhance,/ɪnˈhɑːns/,v. 提高；增强,Good lighting enhances the mood.,好的灯光能提升氛围。,CET6
equivalent,/ɪˈkwɪvələnt/,adj. 相等的；n. 等价物,One mile is equivalent to 1.6 kilometers.,一英里等于 1.6 公里。,CET6
evaluate,/ɪˈvæljueɪt/,v. 评估；评价,We need to evaluate the risks first.,我们需要先评估风险。,CET6
evident,/ˈevɪdənt/,adj. 明显的,Her talent was evident from the start.,她的天赋从一开始就很明显。,CET6
exceed,/ɪkˈsiːd/,v. 超过；超越,Do not exceed the speed limit.,不要超速。,CET6
exhibit,/ɪɡˈzɪbɪt/,v. 展示；n. 展品,The museum exhibits ancient tools.,博物馆展出古代工具。,CET6
facilitate,/fəˈsɪlɪteɪt/,v. 促进；使便利,The tool facilitates communication.,这个工具方便了沟通。,CET6
fluctuate,/ˈflʌktʃueɪt/,v. 波动；起伏,Prices fluctuate with demand.,价格随需求波动。,CET6
fundamental,/ˌfʌndəˈmentl/,adj. 基本的；根本的,Reading is a fundamental skill.,阅读是一项基本技能。,CET6
generate,/ˈdʒenəreɪt/,v. 产生；生成,The panels generate electricity.,这些板子发电。,CET6
guarantee,/ˌɡærənˈtiː/,v. 保证；n. 担保,We cannot guarantee the outcome.,我们无法保证结果。,CET6
illustrate,/ˈɪləstreɪt/,v. 说明；举例,The chart illustrates the trend clearly.,图表清楚地说明了趋势。,CET6
implement,/ˈɪmplɪment/,v. 实施；n. 工具,The plan will be implemented next month.,计划下个月实施。,CET6
imply,/ɪmˈplaɪ/,v. 暗示；意味着,Silence does not imply agreement.,沉默并不意味着同意。,CET6
inevitable,/ɪnˈevɪtəbl/,adj. 不可避免的,Change is inevitable in any organization.,任何组织里的变化都不可避免。,CET6
integrate,/ˈɪntɪɡreɪt/,v. 整合；使融入,The system integrates several services.,这个系统整合了多项服务。,CET6
intense,/ɪnˈtens/,adj. 强烈的；紧张的,There was intense competition for the post.,这个职位的竞争很激烈。,CET6
interpret,/ɪnˈtɜːprɪt/,v. 解释；口译,How do you interpret this result?,你怎么解释这个结果？,CET6
justify,/ˈdʒʌstɪfaɪ/,v. 证明……正当,He tried to justify his decision.,他试图为自己的决定辩解。,CET6
maintain,/meɪnˈteɪn/,v. 维持；主张,It is hard to maintain such a pace.,很难维持这样的节奏。,CET6
modify,/ˈmɒdɪfaɪ/,v. 修改；调整,The design was modified to save cost.,为节省成本修改了设计。,CET6
obtain,/əbˈteɪn/,v. 获得；取得,You need permission to obtain the data.,你需要许可才能获取这些数据。,CET6
persist,/pəˈsɪst/,v. 坚持；持续,If the pain persists, see a doctor.,如果疼痛持续，请就医。,CET6
precise,/prɪˈsaɪs/,adj. 精确的；准确的,Give me the precise figures.,给我准确的数字。,CET6
prohibit,/prəˈhɪbɪt/,v. 禁止,Smoking is prohibited in the building.,楼内禁止吸烟。,CET6
abundant,/əˈbʌndənt/,adj. 丰富的；充裕的,The region has abundant natural resources.,这个地区自然资源丰富。,CET6
""";
}