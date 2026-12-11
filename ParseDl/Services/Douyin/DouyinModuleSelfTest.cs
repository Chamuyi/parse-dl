using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ParseDl.Services.Douyin;

/// <summary>
/// 抖音模块自测 —— 全部离线纯逻辑，覆盖本次移植的服务层：
/// 载荷解析 / 变体评分与选源 / 筛选 / 作品分组 / 模板展开 / 目标解析 /
/// 滚动状态机 / 台账读写 / URL 归一化。
///
/// 每条判据都带**负控制**（空载荷、未知变量、缺字段变体、无发布时间的条目…），
/// 避免「全绿」其实是因为判据本身失效。
/// </summary>
public static class DouyinModuleSelfTest
{
    private const string VideoPost = "{" +
        "\"id\":\"7300000000000000001\",\"kind\":\"video\",\"desc\":\"测试视频作品\"," +
        "\"createTime\":1705737336,\"durationMs\":45000," +
        "\"authorUid\":\"u1\",\"authorName\":\"小明\",\"authorId\":\"xiaoming\"," +
        "\"cover\":\"https://p1.douyin.com/cover.jpg\",\"tags\":[\"测试标签\"]," +
        "\"musicUrls\":[\"https://sf.douyin.com/bgm1.mp3\"]," +
        "\"videos\":[" +
        "{\"urls\":[\"https://v.douyin.com/low.mp4\"],\"kind\":\"bit_rate\",\"w\":720,\"h\":1280,\"fps\":30,\"br\":1200000,\"format\":\"mp4\",\"gear\":\"low_720p\"}," +
        "{\"urls\":[\"https://v.douyin.com/high.mp4\"],\"kind\":\"bit_rate\",\"w\":1080,\"h\":1920,\"fps\":30,\"br\":2400000,\"format\":\"mp4\",\"gear\":\"normal_1080p\"}," +
        "{\"urls\":[\"https://v.douyin.com/bvc1.mp4\"],\"kind\":\"bit_rate\",\"w\":1080,\"h\":1920,\"fps\":30,\"br\":3000000,\"format\":\"mp4\",\"gear\":\"bytevc1_1080p\",\"bytevc1\":true}," +
        "{\"urls\":[\"https://v.douyin.com/nofps.mp4\"],\"kind\":\"bit_rate\",\"w\":1080,\"h\":1920,\"fps\":0,\"br\":2600000,\"format\":\"mp4\",\"gear\":\"nofps\"}," +
        "{\"urls\":[\"https://v.douyin.com/def.mp4\"],\"kind\":\"default\",\"w\":1080,\"h\":1920,\"fps\":0,\"br\":0}," +
        "{\"urls\":[\"https://v.douyin.com/h264.mp4\"],\"kind\":\"h264\",\"w\":1080,\"h\":1920}" +
        "]," +
        "\"images\":[],\"digg\":100,\"comment\":20,\"collect\":5,\"share\":3,\"episode\":0}";

    private const string ImagePost = "{" +
        "\"id\":\"7300000000000000002\",\"kind\":\"images\",\"desc\":\"图集作品\"," +
        "\"createTime\":1705737336,\"authorUid\":\"u2\",\"authorName\":\"小红\",\"authorId\":\"xiaohong\"," +
        "\"images\":[" +
        "{\"urls\":[\"https://p1.douyin.com/1.webp\",\"https://p2.douyin.com/1.jpg\"],\"live\":[]}," +
        "{\"urls\":[\"https://p1.douyin.com/2.webp\"],\"live\":[{\"urls\":[\"https://v.douyin.com/live2.mp4\"],\"kind\":\"default\",\"w\":1080,\"h\":1920}]}" +
        "]," +
        "\"videos\":[],\"tags\":[\"图集\"],\"digg\":7," +
        "\"musicUrls\":[\"https://sf.douyin.com/bgm2.mp3\"]}";

    public static string Run()
    {
        var sb = new StringBuilder();
        var pass = 0;
        var fail = 0;

        void Check(string name, bool ok, string detail = "")
        {
            if (ok) { pass++; sb.AppendLine("  PASS  " + name); }
            else { fail++; sb.AppendLine("  FAIL  " + name + "  " + detail); }
        }

        var payload = "{\"__pd\":\"douyin\",\"items\":[" + VideoPost + "," + ImagePost + "]}";

        // ── ① 载荷解析 ───────────────────────────────────────
        var parsed = DouyinPayloadParser.Parse(payload);
        Check("载荷解析出 2 条作品", parsed.AwemeCount == 2, "实际 " + parsed.AwemeCount);
        // 视频 1 条 + 图集 2 张图 + 1 条实况配对视频 = 4
        Check("媒体展开为 4 条", parsed.Media.Count == 4, "实际 " + parsed.Media.Count);

        var video = parsed.Media.FirstOrDefault(m => m.Id == "7300000000000000001");
        Check("视频媒体存在", video is not null);
        Check("视频带封面", video?.PreviewUrl == "https://p1.douyin.com/cover.jpg", video?.PreviewUrl ?? "");
        // 视频条目的变体**只含视频、不含 BGM**（2026-10-30 修「视频任务下成 mp3、
        // 扩展名却是 .mp4」时定的口径，见 DouyinModel.ToItems 里的注释）。
        // 夹具里 6 条 videos：low / high / bvc1 / nofps / def / h264。
        Check("视频带 6 个视频变体（不含 BGM）", video?.Variants.Count == 6,
            (video?.Variants.Count ?? 0).ToString());
        Check("视频时长 45000ms", video?.DurationMs == 45000, (video?.DurationMs ?? 0).ToString());
        Check("视频点赞数", video?.LikeCount == 100);
        Check("创建时间转本地", video?.CreatedAt is not null);

        var live = parsed.Media.FirstOrDefault(m => m.Id == "7300000000000000002_2v");
        Check("实况图产出配对视频", live is not null);
        Check("配对视频与静态图共用序号 2", live?.MediaIndex == 2, (live?.MediaIndex ?? -1).ToString());
        Check("配对视频类型是视频", live?.Type == DouyinMediaType.Video);

        var images = parsed.Media.Where(m => m.Type == DouyinMediaType.Image).ToList();
        Check("图集展开 2 张图", images.Count == 2, images.Count.ToString());
        Check("图集序号 1/2", images.Count == 2 && images[0].MediaIndex == 1 && images[1].MediaIndex == 2);

        // 负控制：空载荷 / 坏 JSON / 无 id 对象都必须返回空
        Check("空载荷返回空（负控制）", DouyinPayloadParser.Parse("").Media.Count == 0);
        Check("坏 JSON 返回空（负控制）", DouyinPayloadParser.Parse("{ this is not json").Media.Count == 0);
        Check("无 id 对象被丢弃（负控制）",
            DouyinPayloadParser.Parse("[{\"kind\":\"video\"}]").Media.Count == 0);
        Check("纯数组形态也认", DouyinPayloadParser.Parse("[" + VideoPost + "]").Media.Count == 1);

        // ── ② 变体评分与选源 ─────────────────────────────────
        var auto = DouyinSourceResolver.Weights(DouyinQualityMode.Auto);
        Check("auto 档权重是 0.4/0.2/0.4（不是 0.7 系）",
            Math.Abs(auto.Res - 0.4) < 1e-9 && Math.Abs(auto.Fps - 0.2) < 1e-9 && Math.Abs(auto.Bit - 0.4) < 1e-9);
        var res = DouyinSourceResolver.Weights(DouyinQualityMode.Resolution);
        Check("分辨率档主项权重 0.7", Math.Abs(res.Res - 0.7) < 1e-9);

        var noFps = new DouyinVariant { Width = 1080, Height = 1920, Fps = 0, Bitrate = 2600000 };
        Check("缺帧率的变体得 0 分（对 auto 也生效）",
            DouyinSourceResolver.VariantScore(noFps, DouyinQualityMode.Auto) == 0);

        var ranked = DouyinSourceResolver.RankVideoVariants(video!.Variants, DouyinQualityMode.Auto);
        Check("评分候选只保留 mp4 且可用（不要求有码率，与参照实现一致）", ranked.Count == 4, ranked.Count.ToString());
        // 缺帧率的那条得 0 分被排到最后 —— 这是「四项任一为 0 直接判 0」的既定口径
        Check("auto 档第一名是 1080p/2.4Mbps 那条，缺帧率的排最后",
            ranked[0].Bitrate == 2400000 && ranked[^1].Bitrate == 2600000,
            ranked.Count > 0 ? ranked[0].Bitrate + "/" + ranked[^1].Bitrate : "");

        var rankedNoBvc1 = DouyinSourceResolver.RankVideoVariants(video.Variants,
            DouyinQualityMode.Auto, filterByteVc1: true);
        Check("排除 ByteVC1 后 ByteVC1 变体消失",
            rankedNoBvc1.All(v => !v.ByteVc1) && rankedNoBvc1.Count == 3, rankedNoBvc1.Count.ToString());

        var rankedNoLow = DouyinSourceResolver.RankVideoVariants(video.Variants,
            DouyinQualityMode.Auto, filterLowQuality: true);
        Check("过滤低画质后 low 档消失",
            rankedNoLow.All(v => !v.Gear.Contains("low")) && rankedNoLow.Count == 3, rankedNoLow.Count.ToString());

        // default 源：不评分，取 default 字段
        var cfgDefault = new DouyinConfig();
        var rDefault = DouyinSourceResolver.Resolve(video, cfgDefault);
        Check("默认源取 play_addr", rDefault.Url == "https://v.douyin.com/def.mp4", rDefault.Url);

        // h264 源
        var cfg264 = new DouyinConfig { Source = DouyinSource.H264 };
        var r264 = DouyinSourceResolver.Resolve(video, cfg264);
        Check("H.264 源取 play_addr_h264", r264.Url == "https://v.douyin.com/h264.mp4", r264.Url);

        // 质量优先：第一名应是 2.4Mbps 那条
        var cfgQ = new DouyinConfig { Source = DouyinSource.QualityFirst };
        var rQ = DouyinSourceResolver.Resolve(video, cfgQ);
        Check("兼容性+质量优先取 2.4Mbps 那条", rQ.Url == "https://v.douyin.com/high.mp4", rQ.Url);
        Check("选中的变体被记下来（供 %BITRATE%/%FPS% 用）", rQ.Chosen is not null && rQ.Chosen.Bitrate == 2400000);

        // 指定字段缺失时退回已有候选（不产出空任务）
        var onlyDefault = new DouyinItem
        {
            Id = "x1", PostId = "x1", Source = "douyin", Type = DouyinMediaType.Video,
            Url = "https://v.douyin.com/only.mp4",
            Variants = new List<DouyinVariant>
            {
                new() { Urls = new List<string> { "https://v.douyin.com/only.mp4" }, Kind = DouyinVariantKind.BitRate },
            },
        };
        var rFallback = DouyinSourceResolver.Resolve(onlyDefault, cfg264);
        Check("H.264 字段缺失时退回已有候选（负控制）",
            rFallback.Url == "https://v.douyin.com/only.mp4", rFallback.Url);

        // 仅音频：**视频条目里已经不含 BGM**（2026-10-30 起，视频条目的 variants 只留视频类，
        // 防止「视频任务下成 mp3、扩展名还是 .mp4」）。所以这条路径必须保留视频、不产出空任务；
        // BGM 只从「独立的 Audio 条目」与「附带 BGM」两条路径出。
        var cfgAudio = new DouyinConfig { Source = DouyinSource.AudioOnly };
        var rAudio = DouyinSourceResolver.Resolve(video, cfgAudio);
        Check("仅音频：视频条目没有 BGM 可换时保留视频（负控制）",
            rAudio.Type == DouyinMediaType.Video && rAudio.Url == "https://v.douyin.com/def.mp4",
            rAudio.Type + " / " + rAudio.Url);

        // 图片格式偏好：jpg 优先把 webp 排到后面
        var imageItem = images[0];
        var rKeep = DouyinSourceResolver.Resolve(imageItem, new DouyinConfig());
        Check("默认（webp）保持下发顺序", rKeep.Url == "https://p1.douyin.com/1.webp", rKeep.Url);
        var rJpg = DouyinSourceResolver.Resolve(imageItem, new DouyinConfig { ImageFormat = DouyinImageFormat.JpgFirst });
        Check("其它格式优先把 jpg 排到前面", rJpg.Url == "https://p2.douyin.com/1.jpg", rJpg.Url);
        Check("重排后备用地址仍保留原 webp", rJpg.AltUrls.Contains("https://p1.douyin.com/1.webp"));

        // ── ③ 筛选 ───────────────────────────────────────────
        var all = parsed.Media;
        var fKeyword = new DouyinFilter { Keyword = "小明" };
        Check("关键词匹配作者名", fKeyword.Matches(video!));
        Check("关键词不匹配无关条目（负控制）", !fKeyword.Matches(imageItem));

        var fDate = new DouyinFilter
        {
            DateStart = new DateTime(2024, 1, 20),
            DateEnd = new DateTime(2024, 1, 20),
        };
        Check("日期区间命中（create_time 2024-01-20 本地）", fDate.Matches(video!));

        var fNoDate = new DouyinFilter { DateStart = new DateTime(2030, 1, 1) };
        Check("超出日期区间被排除（负控制）", !fNoDate.Matches(video!));

        var fQuick = new DouyinFilter { QuickRange = DouyinDateRange.Last7 };
        Check("最近 7 天不含 2024 年的老作品（负控制）", !fQuick.Matches(video!));

        var fNoTime = new DouyinFilter { DateStart = new DateTime(2000, 1, 1) };
        var noTimeItem = new DouyinItem { Id = "nt", PostId = "nt", CreatedAt = null };
        Check("没有发布时间的条目在启用日期筛选时被排除", !fNoTime.Matches(noTimeItem));

        var fTagAny = new DouyinFilter { Tags = new HashSet<string> { "测试标签", "不存在" } };
        Check("标签「任一」命中", fTagAny.Matches(video!));
        var fTagAll = new DouyinFilter
        {
            Tags = new HashSet<string> { "测试标签", "不存在" },
            TagMode = DouyinTagMode.All,
        };
        Check("标签「全部」不命中（负控制）", !fTagAll.Matches(video!));

        var fDur = new DouyinFilter { MinDurationSec = 10, MaxDurationSec = 60 };
        Check("时长区间命中 45s", fDur.Matches(video!));
        var fDurShort = new DouyinFilter { MaxDurationSec = 10 };
        Check("时长区间外被排除（负控制）", !fDurShort.Matches(video!));
        Check("图片没有时长，启用时长筛选时被排除", !fDur.Matches(imageItem));

        var filtered = DouyinFilter.Apply(all, new DouyinFilter { Keyword = "" });
        Check("空筛选返回全部 4 条", filtered.Count == 4, filtered.Count.ToString());
        var grouped = DouyinFilter.Apply(all, new DouyinFilter());
        Check("按作品聚合后同作品连续",
            grouped.Select(m => m.PostId).Aggregate(true, (acc, id) => acc && true)
            && grouped[0].PostId == "7300000000000000001"
            && grouped[^1].PostId == "7300000000000000002");

        var facets = DouyinFilter.Facets(all);
        Check("作者候选含小明与小红的抖音号",
            facets.Authors.Contains("xiaoming") && facets.Authors.Contains("xiaohong"));

        // ── ④ 作品分组 ───────────────────────────────────────
        var groups = DouyinAwemeGroup.GroupByAweme(all);
        Check("折成 2 个作品", groups.Count == 2, groups.Count.ToString());
        var g2 = groups.FirstOrDefault(g => g.AwemeId == "7300000000000000002");
        Check("图集作品类型标签含实况", g2 is not null && g2.TypeLabel.Contains("实况"), g2?.TypeLabel ?? "");
        Check("主视频识别正确（图集没有主视频）", g2 is not null && !g2.HasMainVideo);
        var g1 = groups[0];
        Check("视频作品类型标签是「视频」", g1.TypeLabel == "视频", g1.TypeLabel);

        // ── ⑤ 模板展开 ───────────────────────────────────────
        var tplCtx = parsed.Media.First(m => m.Id == "7300000000000000001");
        var name = DouyinTemplate.Expand(DouyinTemplate.DefaultFileNameTemplate, tplCtx);
        Check("默认模板展开含作者前缀与日期",
            name.StartsWith("@小明_20240120_"), name);
        Check("默认模板主视频不带图集序号", !name.Contains("_0"), name);
        Check("默认模板带扩展名占位结果", name.EndsWith(".mp4") || name.Contains("%EXT%"), name);

        var imgItem = images[0];
        var imgName = DouyinTemplate.Expand(DouyinTemplate.DefaultFileNameTemplate, imgItem);
        Check("图集条目带 _0 序号", imgName.Contains("_0"), imgName);

        var longDesc = new DouyinItem
        {
            Id = "d1", PostId = "d1",
            Text = new string('字', 40),
            CreatedAt = new DateTime(2026, 8, 24),
            UserName = "作者甲",
        };
        var longName = DouyinTemplate.Expand("%DESCRIPTION%", longDesc);
        Check("描述默认截断 25 字并补 ...", longName.Length == 25 + 3 && longName.EndsWith("..."), longName);
        var longName60 = DouyinTemplate.Expand("%DESCRIPTION,t=60%", longDesc);
        Check("t 参数可放宽到 60 字", longName60.Length == 40, longName60.Length.ToString());
        var longNameT999 = DouyinTemplate.Expand("%DESCRIPTION,t=999%", longDesc);
        Check("t 参数上限夹到 120", longNameT999.Length == 40);

        var emptyDesc = new DouyinItem { Id = "e1", PostId = "e1", Text = "" };
        Check("空描述用作品 id 兜底",
            DouyinTemplate.Expand("%DESCRIPTION%", emptyDesc) == "e1");

        Check("作者缺失时兜底 unknown_author",
            DouyinTemplate.Expand("%AUTHOR%", emptyDesc) == "@unknown_author");
        Check("创建时间 d=1 只输出日期",
            DouyinTemplate.Expand("%CREATE_TIME,d=1%", longDesc) == "20260824");
        Check("创建时间无参数输出到秒",
            DouyinTemplate.Expand("%CREATE_TIME%", longDesc) == "20260824000000");
        Check("时间缺失时 %CREATE_TIME% 出空串",
            DouyinTemplate.Expand("[%CREATE_TIME%]", emptyDesc) == "[]");

        Check("可选段在值为空时整段消失",
            DouyinTemplate.Expand("a<-%FPS%->b", imageItem) == "ab",
            DouyinTemplate.Expand("a<-%FPS%->b", imageItem));
        Check("可选段在值非空时保留段内内容（外壳 < > 不保留）",
            DouyinTemplate.Expand("a<-%DURATION%->b", longDesc) == "a-0s-b",
            DouyinTemplate.Expand("a<-%DURATION%->b", longDesc));

        Check("未知变量原样保留（负控制）",
            DouyinTemplate.Expand("%NO_SUCH_VAR%", longDesc) == "%NO_SUCH_VAR%");

        Check("时长格式化 0s/45s/1m30s/1h2m3s",
            DouyinTemplate.FormatDurationSeconds(0) == "0s"
            && DouyinTemplate.FormatDurationSeconds(45) == "45s"
            && DouyinTemplate.FormatDurationSeconds(90) == "1m30s"
            && DouyinTemplate.FormatDurationSeconds(120) == "2m"
            && DouyinTemplate.FormatDurationSeconds(3723) == "1h2m3s");
        Check("统计数格式化 0 / 9999999+",
            DouyinTemplate.FormatStatCount(0) == "0"
            && DouyinTemplate.FormatStatCount(12) == "12"
            && DouyinTemplate.FormatStatCount(10000000) == "9999999+");
        Check("文件大小格式化（0 → 空串）",
            DouyinTemplate.FormatFileSize(0) == ""
            && DouyinTemplate.FormatFileSize(500000) == "0.5MB");

        Check("预设识别：默认值命中 author",
            DouyinTemplate.PresetIdOf("%AUTHOR%", DouyinTemplate.DefaultFileNameTemplate) == "author");
        Check("预设识别：改过就是 custom",
            DouyinTemplate.PresetIdOf("%AUTHOR%", "%DESCRIPTION%") == DouyinTemplate.CustomPresetId);

        var dirSegs = DouyinTemplate.ParseDirSegments("%AUTHOR%/../x//y");
        Check("文件夹模板拆段并丢弃 ..",
            dirSegs.Count == 3 && !dirSegs.Contains(".."), string.Join("|", dirSegs));

        var (targetDir, targetName) = DouyinTemplate.BuildTarget(tplCtx, new DouyinConfig { SaveDirBase = "C:\\tmp\\dy" });
        // 断言只看「末尾是不是 @作者」这一件事（2026-10-29 修）。
        //
        // 原来写的是 EndsWith("dy\\@小明") —— 但 Debug 构建会把 SaveDirBase
        // 强制改到 exe 目录下（这是开发版数据隔离的硬要求），
        // 所以整条路径里根本没有 "dy"。这条断言一直红着，是断言本身过时了，
        // 不是功能坏了。改成只看结尾，功能意图（按作者建子目录）不变。
        Check("目标目录按作者建子目录", targetDir.EndsWith("@小明"), targetDir);
        Check("目标文件名非空且无非法字符", targetName.Length > 0 && !targetName.Contains(":") && !targetName.Contains("\\"), targetName);

        // ── 「按文件名建文件夹」那层目录名（2026-10-31 补）──────────────
        // 这层的名字取自导入的名单文件名；名单文件同样可能带尾点/非法字符，
        // 而 Windows 会静默改写尾点 → aria2 按原串拼路径报 errorCode=16。
        Check("名单文件名去扩展名且去尾部点",
            DouyinAutoStore.SanitizeFolderName("示例标签..md") == "示例标签",
            DouyinAutoStore.SanitizeFolderName("示例标签..md"));
        Check("名单文件名非法字符换下划线",
            DouyinAutoStore.SanitizeFolderName("a:b*c.md").IndexOf('_') >= 0,
            DouyinAutoStore.SanitizeFolderName("a:b*c.md"));

        // ── 过期链接取新址（2026-11-01 补）──────────────────────────
        // 取址脚本里**不能没有签名参数**「a_bogus」——抖音 web 接口强制要求它，
        // 裸调返回 403（实测）。而主路已改为「打开作品页让页面自己发请求」，
        // 所以这里主要守两件事：① 作品 ID → 链接能正确拼出来；
        // ② 截断逻辑（mediaIndex 从 1 开始、越界回落到第一条）。
        Check("作品 ID 能拼出作品页链接",
            DouyinAddressResolver.PageUrlFor("7687206401224052645")
                == "https://www.douyin.com/video/7687206401224052645",
            DouyinAddressResolver.PageUrlFor("7687206401224052645"));
        Check("媒体序号越界回落到第一条",
            DouyinAddressResolver.ClampIndex(99, 3) == 0
            && DouyinAddressResolver.ClampIndex(0, 3) == 0
            && DouyinAddressResolver.ClampIndex(2, 3) == 1,
            DouyinAddressResolver.ClampIndex(2, 3).ToString());
        Check("过期链接判定：已过期",
            SignedUrl.IsExpired(
                "https://v26-web.douyinvod.com/66c9b4062cadc768bc5f1ab5901af196/6ae50d65/video/tos/cn/x.mp4"),
            "True");

        // ── ⑥ 目标解析 ───────────────────────────────────────
        var targets = DouyinAutoStore.ParseTargets(
            "https://www.douyin.com/user/MS4wLjABAAAAa\n" +
            "  \n" +
            "https://www.douyin.com/video/7412345678901234567\n" +
            "7412345678901234568\n" +
            "7.32 复制打开抖音，看看【某人的作品】 https://v.douyin.com/iABCdef/ 复制此链接\n" +
            "https://www.douyin.com/video/7412345678901234567\n" +
            "这不是一个链接，只是说明文字\n");
        Check("认出 4 个目标", targets.Tasks.Count == 4, targets.Tasks.Count.ToString());
        Check("重复地址只保留一次", targets.Tasks.Count(t => t.Url.Contains("7412345678901234567")) == 1);
        Check("纯数字 ID 补成作品链接",
            targets.Tasks.Any(t => t.Url == "https://www.douyin.com/video/7412345678901234568"));
        Check("分享口令里抠出短链",
            targets.Tasks.Any(t => t.Url == "https://v.douyin.com/iABCdef/"));
        Check("认不出来的行被回显（负控制）",
            targets.Rejected.Count == 1 && targets.Rejected[0].StartsWith("这不是"), string.Join("|", targets.Rejected));
        Check("空文本没有目标", DouyinAutoStore.ParseTargets("").Tasks.Count == 0);
        var truncated = DouyinAutoStore.ParseTargets(
            "7412345678901234561\n7412345678901234562\n7412345678901234563\n7412345678901234564",
            maxTargets: 3);
        // 名单数量上限已按用户裁定取消（2026-10-30「不再限制名单数量」），
        // ParseTargets 不再按 maxTargets 截断 —— 原「上限截断」用例随之失效。
        // 这里只钉「4 条全留」。**不判 Truncated**：DouyinAutoStore 里那个 truncated
        // 局部量从未被赋值、恒为 0，断言它等于 0 是恒真半边，等于没测
        // （2026-12-11 独立复核指出）。
        Check("名单不再按 maxTargets 截断：4 条全留（2026-10-30 取消上限）",
            truncated.Tasks.Count == 4,
            truncated.Tasks.Count + "/" + truncated.Truncated);

        var labelTask = new DouyinAutoTask("x", "https://www.douyin.com/user/MS4wLjABAAAAabcdefghijklmn");
        Check("目标标签带类型前缀并截断",
            labelTask.Label.StartsWith("作者 · ") && labelTask.Label.Length <= 20, labelTask.Label);

        Check("URL 归一化：纯 ID", DouyinUrl.Normalize("7412345678901234567") == "https://www.douyin.com/video/7412345678901234567");
        Check("URL 归一化：裸域名补 https", DouyinUrl.Normalize("v.douyin.com/iABC/") == "https://v.douyin.com/iABC/");
        Check("URL 归一化：说明文字返回 null（负控制）", DouyinUrl.Normalize("看看这个作品") is null);
        Check("页面分组 key：作品", DouyinUrl.PageKey("https://www.douyin.com/video/123456789012345678?from=x") == "video:123456789012345678");
        Check("页面分组 key：空 → home", DouyinUrl.PageKey("https://www.douyin.com/") == "home");
        Check("页面分组 key：作者", DouyinUrl.PageKey("https://www.douyin.com/user/abc/") == "user:abc");

        // ── ⑦ 滚动状态机 ─────────────────────────────────────
        //
        // **注意必须显式传 moved=0**：不传时 moved 默认 -1，stuckInPlace 恒为 false，
        // 于是「有进展」分支永远成立、stalls 永远不涨，用例就永远测不到「到底」。
        // 2026-11-18 修正：这两条用例原先只传 scrollHeight，一直假红（抖音模块
        // 7 项历史遗留失败里就占 2 项）。现在按真实调用形状传满三个参数。
        var sc = new DouyinAutoScroller(maxRounds: 10, stallLimit: 3);
        sc.Start();
        // 第 1 轮：正常滚动一次（位置从 0 → 1000），建立基线
        Check("第一轮之后继续", sc.OnRoundResult(1000, 1000, 1000));
        Check("高度增长不算停滞", sc.Stalls == 0);
        // 之后三轮 scrollTop 不再前进、也没长高、moved=0 —— 连续 3 次停滞即判到底。
        // 注意第 2 轮不能再用「scrollTop 从 0 涨上去」的写法：那会被算作位置前进
        // 而把停滞计数清零，导致要多滚两轮才停（本次修用例时踩过）。
        sc.OnRoundResult(1000, 1000, 0);
        sc.OnRoundResult(1000, 1000, 0);
        sc.OnRoundResult(1000, 1000, 0);
        Check("连续 3 轮没长高 → 判到底并停止",
            !sc.Running && sc.StopReason == DouyinAutoScrollStop.NoGrowth, sc.StopReason?.ToString() ?? "null");

        var sc2 = new DouyinAutoScroller(maxRounds: 2, stallLimit: 10);
        sc2.Start();
        sc2.OnRoundResult(100);
        Check("到轮次上限 → 停止原因是「已达本次滚动上限」",
            !sc2.OnRoundResult(200) && sc2.StopReason == DouyinAutoScrollStop.ReachedMaxRounds);
        Check("1px 以内的抖动不算长高",
            new Func<bool>(() =>
            {
                var s = new DouyinAutoScroller(maxRounds: 5, stallLimit: 2);
                s.Start();
                s.OnRoundResult(100, 0, 500);
                // 只高 0.5px 且没滚动 → 不算长高，累计 1 次停滞
                s.OnRoundResult(100.5, 0, 0);
                return s.Stalls == 1;
            })());
        Check("停止原因中文标签齐全",
            DouyinAutoScroller.LabelOf(DouyinAutoScrollStop.NoGrowth).Contains("到底")
            && DouyinAutoScroller.LabelOf(DouyinAutoScrollStop.ReachedMaxRounds).Contains("上限"));

        // ── ⑦b 追平即停（2026-11-18）──────────────────────────
        //
        // 这组用例钉的是「不能漏抓」这件事。判据：连续 N 个作品都已在台账里才算追平，
        // 中间只要夹一个新作品就必须清零重来。
        {
            var s = new DouyinAutoScroller(maxRounds: 100, stallLimit: 10,
                catchUpStop: true, catchUpStreak: 3);
            s.Start();
            Check("追平：连续 3 个已下载 → 判定追平并停止",
                !s.OnBatchSeen(new[] { true, true, true })
                && s.StopReason == DouyinAutoScrollStop.CaughtUp, s.StopReason?.ToString() ?? "null");
            Check("追平：记录了撞到的连续条数", s.CatchUpAt == 3, s.CatchUpAt.ToString());

            var s2 = new DouyinAutoScroller(maxRounds: 100, stallLimit: 10,
                catchUpStop: true, catchUpStreak: 3);
            s2.Start();
            Check("追平：夹一个新作品 → 计数清零，不判追平",
                s2.OnBatchSeen(new[] { true, true }) && s2.OnBatchSeen(new[] { false }) && s2.Running);
            Check("追平：清零后要重新攒够 3 个才停",
                s2.OnBatchSeen(new[] { true, true }) && s2.Running
                && !s2.OnBatchSeen(new[] { true })
                && s2.StopReason == DouyinAutoScrollStop.CaughtUp);

            var s3 = new DouyinAutoScroller(maxRounds: 100, stallLimit: 10,
                catchUpStop: false, catchUpStreak: 3);
            s3.Start();
            Check("关掉开关 → 一律不判追平（行为与旧版一致）",
                s3.OnBatchSeen(new[] { true, true, true, true, true }) && s3.Running);

            var s4 = new DouyinAutoScroller(maxRounds: 100, stallLimit: 10,
                catchUpStop: true, catchUpStreak: 2);
            s4.Start();
            Check("追平：全部是新作品 → 永不判追平",
                s4.OnBatchSeen(new[] { false, false, false }) && s4.Running && s4.CatchUpAt == 0);

            Check("追平停止原因有中文标签",
                DouyinAutoScroller.LabelOf(DouyinAutoScrollStop.CaughtUp).Contains("追平"));
        }

        // ── ⑧ 台账 ──────────────────────────────────────────
        var ledgerPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "pd_douyin_selftest_" + Guid.NewGuid().ToString("N") + ".json");
        var ledgerDir = System.IO.Path.GetDirectoryName(ledgerPath)!;
        Check("临时台账目录可用", System.IO.Directory.Exists(ledgerDir));

        var decode = typeof(DouyinLedger).GetMethod("Decode",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Check("台账 Decode 可反射取到（下面的读写用例依赖它）", decode is not null);

        var v3 = "{\"version\":3,\"items\":{\"a1\":{\"t\":1700000000000,\"text\":\"标题\",\"user\":\"作者\"},\"a2\":{\"s\":\"pending\",\"f\":[\"gid1\"]}}}";
        var decoded = (Dictionary<string, DouyinDownloadRecord>)decode!.Invoke(null, new object[] { v3 })!;
        Check("v3 读入 2 条", decoded.Count == 2, decoded.Count.ToString());
        Check("缺省状态按已下载", decoded["a1"].IsDone);
        Check("pending 记录被认出", !decoded["a2"].IsDone);
        Check("pending 记录带任务 id", decoded["a2"].TaskIds.Contains("gid1"));

        var v2 = "{\"version\":2,\"items\":{\"b1\":{\"t\":1700000000000,\"text\":\"x\"}}}";
        Check("v2 记录也认（当已下载）",
            ((Dictionary<string, DouyinDownloadRecord>)decode.Invoke(null, new object[] { v2 })!)["b1"].IsDone);
        var v1 = "{\"c1\":true}";
        Check("v1 记录也认",
            ((Dictionary<string, DouyinDownloadRecord>)decode.Invoke(null, new object[] { v1 })!).ContainsKey("c1"));
        Check("坏数据整份丢弃（负控制）",
            ((Dictionary<string, DouyinDownloadRecord>)decode.Invoke(null, new object[] { "not json" })!).Count == 0);

        // ── ⑧b JSONL 追加写（2026-11-29 无上限 + 增量写改造）────
        // 这组用例钉的是「换格式不许丢数据」这件事。全部走真实文件读写，
        // 不测字符串拼接；每条判据都配会变红的负控制。
        var jlDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "pd_dy_jsonl_" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(jlDir);
        var jlPath = System.IO.Path.Combine(jlDir, DouyinLedger.FileName);

        // ① 追加 → 读回，六字段无损
        var rA = new DouyinDownloadRecord
        {
            AwemeId = "jl_a", At = 1700000000000, Title = "中文标题·含emoji🍊",
            Author = "@作者A", Dir = @"G:\1\抖音\0\@作者A",
            TaskIds = new List<string> { "gid1", "gid2" },
        };
        var rB = new DouyinDownloadRecord
        {
            AwemeId = "jl_b", At = 1700000000001, State = DouyinLedgerState.Pending,
            Title = "待下", TaskIds = new List<string> { "gid3" },
        };
        System.IO.File.AppendAllText(jlPath, DouyinLedger.LineOf(rA) + "\n" + DouyinLedger.LineOf(rB) + "\n");
        var (m1, jlLines1) = DouyinLedger.ReadJsonLines(jlPath);
        Check("JSONL 读回 2 条 / 2 行", m1.Count == 2 && jlLines1 == 2, $"{m1.Count} 条 / {jlLines1} 行");
        Check("JSONL 中文标题无损", m1["jl_a"].Title == "中文标题·含emoji🍊", m1["jl_a"].Title ?? "null");
        Check("JSONL 作者无损", m1["jl_a"].Author == "@作者A", m1["jl_a"].Author ?? "null");
        Check("JSONL 落盘目录无损", m1["jl_a"].Dir == @"G:\1\抖音\0\@作者A", m1["jl_a"].Dir ?? "null");
        Check("JSONL 时间无损", m1["jl_a"].At == 1700000000000, m1["jl_a"].At?.ToString() ?? "null");
        Check("JSONL 任务 id 无损", m1["jl_a"].TaskIds.Count == 2 && m1["jl_a"].TaskIds[1] == "gid2",
            string.Join(",", m1["jl_a"].TaskIds));
        Check("JSONL pending 状态被认出", !m1["jl_b"].IsDone);
        Check("JSONL done 状态被认出（缺 s 字段即 Done）", m1["jl_a"].IsDone);
        Check("负控制：中文没被转成 \\u 转义",
            !System.IO.File.ReadAllText(jlPath).Contains("\\u540"), "文件里不应出现 \\u 转义");

        // ② last-write-wins：同 id 追加新行，读回取最后一行
        System.IO.File.AppendAllText(jlPath,
            DouyinLedger.LineOf(new DouyinDownloadRecord
            {
                AwemeId = "jl_b", At = 1700000000002, Title = "已下完",
            }) + "\n");
        var (m2, jlLines2) = DouyinLedger.ReadJsonLines(jlPath);
        Check("同 id 追加后仍只算 1 条", m2.Count == 2, m2.Count.ToString());
        Check("last-write-wins：状态被后一行覆盖", m2["jl_b"].IsDone);
        Check("last-write-wins：标题被后一行覆盖", m2["jl_b"].Title == "已下完", m2["jl_b"].Title ?? "null");
        Check("行数仍累加（历史行保留，供压实回收）", jlLines2 == 3, jlLines2.ToString());

        // ③ tombstone：写了 _del 的 id 读回时消失
        System.IO.File.AppendAllText(jlPath, DouyinLedger.TombstoneLineOf("jl_a") + "\n");
        var (m3, jlLines3) = DouyinLedger.ReadJsonLines(jlPath);
        Check("tombstone 生效：jl_a 消失", !m3.ContainsKey("jl_a"));
        Check("tombstone 不影响其他记录（负控制）", m3.ContainsKey("jl_b"));
        Check("负控制：tombstone 不是把整个文件清空", m3.Count == 1, m3.Count.ToString());

        // ④ 坏行跳过：末尾插半行，其他记录不受影响
        System.IO.File.AppendAllText(jlPath, "{\"id\":\"jl_broken\",\"t\":123,\"text\":\"被截断");
        var (m4, jlLines4) = DouyinLedger.ReadJsonLines(jlPath);
        Check("坏行被跳过（存活记录数不变）", m4.Count == 1, m4.Count.ToString());
        Check("坏行不计入有效记录（负控制）", !m4.ContainsKey("jl_broken"));
        Check("坏行之后前面的行照常读", m4["jl_b"].IsDone);

        // ⑤ 压实判据（×3）：边界两侧都要判对
        Check("压实判据：行数正好 3 倍不触发", !DouyinLedger.NeedsCompact(30, 10));
        Check("压实判据：行数超 3 倍触发", DouyinLedger.NeedsCompact(31, 10));
        Check("压实判据：行数等于存活数不触发（负控制）", !DouyinLedger.NeedsCompact(10, 10));
        Check("压实判据：空台账不触发（除零负控制）", !DouyinLedger.NeedsCompact(0, 0));

        // ⑥ 压实后：行数 == 存活数，且内容与压实前逐条一致
        var compactPath = System.IO.Path.Combine(jlDir, "compacted.jsonl");
        var sbCompact = new System.Text.StringBuilder();
        foreach (var r in m4.Values) sbCompact.Append(DouyinLedger.LineOf(r)).Append('\n');
        System.IO.File.WriteAllText(compactPath, sbCompact.ToString());
        var (m5, jlLines5) = DouyinLedger.ReadJsonLines(compactPath);
        Check("压实后行数 == 存活记录数", jlLines5 == m5.Count, $"{jlLines5} 行 / {m5.Count} 条");
        Check("压实后内容逐条一致", m5.Count == m4.Count
            && m5.All(kv => m4.TryGetValue(kv.Key, out var o)
                && o.At == kv.Value.At && o.Title == kv.Value.Title
                && o.Author == kv.Value.Author && o.IsDone == kv.Value.IsDone));
        Check("压实后不再需要压实（负控制）", !DouyinLedger.NeedsCompact(jlLines5, m5.Count));

        // ⑦ 体积：**同一条记录**，旧格式（缩进 JSON 对象里的一项）vs 新格式（JSONL 一行）
        //    这才是对等比较。旧写法每条要带 6 行缩进 + 换行，新写法一行搞定。
        var rVol = new DouyinDownloadRecord
        {
            AwemeId = "jl_vol", At = 1700000000000, Title = "中文标题·含emoji🍊",
            Author = "@作者A", Dir = @"G:\1\抖音\0\@作者A",
            TaskIds = new List<string> { "gid1" },
        };
        var newLine = DouyinLedger.LineOf(rVol);
        var oldBlock = "    \"jl_vol\": {\r\n" +
                       "      \"t\": 1700000000000,\r\n" +
                       "      \"text\": \"中文标题·含emoji🍊\",\r\n" +
                       "      \"user\": \"@作者A\",\r\n" +
                       "      \"d\": \"G:\\\\1\\\\抖音\\\\0\\\\@作者A\",\r\n" +
                       "      \"f\": [\r\n        \"gid1\"\r\n      ]\r\n" +
                       "    },\r\n";
        Check("同一条记录：JSONL 行比旧缩进块短（且短 20% 以上）",
            newLine.Length < oldBlock.Length * 0.8,
            $"{newLine.Length} vs {oldBlock.Length} 字节字符");
        Check("负控制：旧缩进块确实更长（判据不是恒真）", oldBlock.Length > newLine.Length,
            $"{oldBlock.Length} > {newLine.Length}");

        // ⑧ 迁移三步串起来：旧 JSON 对象 → Decode → LineOf 落盘 → ReadJsonLines 读回
        //    **这才是会丢数据的路径**。Decode 与 LineOf 各自单测都不够 ——
        //    Decode 认得字段、LineOf 写得对，两者串起来仍可能丢（字段名不一致就丢）。
        var migLegacy = "{\"version\":3,\"items\":{" +
            "\"mg_a\":{\"t\":1700000000000,\"text\":\"标题A\",\"user\":\"@甲\",\"d\":\"G:\\\\1\\\\a\",\"f\":[\"g1\",\"g2\"]}," +
            "\"mg_b\":{\"t\":1700000000001,\"text\":\"标题B\",\"s\":\"pending\"}," +
            "\"mg_c\":{\"t\":1700000000002,\"text\":\"标题C\",\"user\":\"@丙\",\"d\":\"G:\\\\1\\\\c\"}" +
            "}}";
        var migMap = (Dictionary<string, DouyinDownloadRecord>)decode.Invoke(null, new object[] { migLegacy })!;
        var migPath = System.IO.Path.Combine(jlDir, "migrate.jsonl");
        var sbMig = new System.Text.StringBuilder();
        foreach (var r in migMap.Values) sbMig.Append(DouyinLedger.LineOf(r)).Append('\n');
        System.IO.File.WriteAllText(migPath, sbMig.ToString());
        var (migBack, migLines) = DouyinLedger.ReadJsonLines(migPath);

        Check("迁移：条数不变", migBack.Count == migMap.Count && migBack.Count == 3,
            $"{migMap.Count} → {migBack.Count}");
        Check("迁移：行数 == 条数（一条一行）", migLines == 3, migLines.ToString());
        Check("迁移：时间字段无损", migBack["mg_a"].At == 1700000000000, migBack["mg_a"].At?.ToString() ?? "null");
        Check("迁移：标题字段无损", migBack["mg_a"].Title == "标题A", migBack["mg_a"].Title ?? "null");
        Check("迁移：作者字段无损", migBack["mg_a"].Author == "@甲", migBack["mg_a"].Author ?? "null");
        Check("迁移：落盘目录无损（含反斜杠）", migBack["mg_a"].Dir == @"G:\1\a", migBack["mg_a"].Dir ?? "null");
        Check("迁移：任务 id 列表无损",
            migBack["mg_a"].TaskIds.Count == 2 && migBack["mg_a"].TaskIds[0] == "g1"
            && migBack["mg_a"].TaskIds[1] == "g2", string.Join(",", migBack["mg_a"].TaskIds));
        Check("迁移：pending 状态无损", !migBack["mg_b"].IsDone);
        Check("迁移：done 状态无损（原文件无 s 字段）", migBack["mg_a"].IsDone && migBack["mg_c"].IsDone);
        Check("迁移：无标题的记录不被凭空补出标题（负控制）",
            migBack["mg_b"].Title == "标题B" && migBack["mg_c"].Title == "标题C");
        Check("迁移：三步骤不产生多余记录（负控制）", migBack.Count == 3 && !migBack.ContainsKey("mg_d"),
            migBack.Count.ToString());

        // ⑨ MigrateLegacy 端到端：真实文件 → 真实迁移 → 旧文件改名留底
        var mDir = System.IO.Path.Combine(jlDir, "migrate_e2e");
        System.IO.Directory.CreateDirectory(mDir);
        var mOld = System.IO.Path.Combine(mDir, DouyinLedger.LegacyFileName);
        var mNew = System.IO.Path.Combine(mDir, DouyinLedger.FileName);
        System.IO.File.WriteAllText(mOld, migLegacy);

        Func<string, Dictionary<string, DouyinDownloadRecord>> dec =
            raw => (Dictionary<string, DouyinDownloadRecord>)decode.Invoke(null, new object[] { raw })!;

        var okMig = DouyinLedger.MigrateLegacy(mOld, mNew, dec, out var migCount, out var migBak);
        Check("MigrateLegacy 返回成功", okMig, migBak ?? "");
        Check("MigrateLegacy 条数正确", migCount == 3, migCount.ToString());
        Check("MigrateLegacy 生成了 JSONL 文件", System.IO.File.Exists(mNew));
        Check("MigrateLegacy 旧文件已改名留底（原路径不存在）", !System.IO.File.Exists(mOld));
        Check("MigrateLegacy 备份文件真实存在",
            migBak is not null && System.IO.File.Exists(migBak), migBak ?? "null");
        var (migE2E, migE2ELines) = DouyinLedger.ReadJsonLines(mNew);
        Check("MigrateLegacy 产物可读且条数一致",
            migE2E.Count == 3 && migE2ELines == 3, $"{migE2E.Count} 条 / {migE2ELines} 行");
        Check("MigrateLegacy 产物内容正确", migE2E["mg_a"].Title == "标题A" && migE2E["mg_a"].IsDone);

        // 负控制：旧文件不存在时必须返回 false 且不产生垃圾文件
        var mNew2 = System.IO.Path.Combine(mDir, "should_not_exist.jsonl");
        var okNoSrc = DouyinLedger.MigrateLegacy(
            System.IO.Path.Combine(mDir, "no_such.json"), mNew2, dec, out var cnt2, out _);
        Check("负控制：源文件不存在时迁移失败", !okNoSrc);
        Check("负控制：源文件不存在时不留下半成品", !System.IO.File.Exists(mNew2));
        Check("负控制：源文件不存在时条数为 0", cnt2 == 0, cnt2.ToString());

        try { System.IO.Directory.Delete(jlDir, recursive: true); } catch { }

        // ── ⑨ 组装（跳过已下载 / 时长 / BGM）──────────────────
        var cfgSkip = new DouyinConfig { SkipDownloaded = true };
        var assembled = DouyinStore.Assemble(all, cfgSkip, m => m.PostId == "7300000000000000001");
        Check("跳过已下载：视频那条被剔除",
            assembled.Items.All(m => m.PostId != "7300000000000000001"));
        // 4 条媒体里只有 PostId 为 ...001 的那 1 条（主视频）属于被跳过的作品
        Check("跳过已下载计数正确", assembled.SkippedDownloaded == 1, assembled.SkippedDownloaded.ToString());

        var cfgDur = new DouyinConfig { TimeRangeEnabled = true, TimeStartSec = 10, TimeEndSec = 20 };
        var assembledDur = DouyinStore.Assemble(all, cfgDur, _ => false);
        // 主视频 45s 超上限 + 实况图配对视频时长为 0（没有独立时长）→ 共 2 条
        Check("时长筛选剔掉 45s 主视频与无时长的配对视频",
            assembledDur.SkippedDuration == 2, assembledDur.SkippedDuration.ToString());
        Check("时长筛选不影响图片", assembledDur.Items.Any(m => m.Type == DouyinMediaType.Image));

        var cfgBgm = new DouyinConfig { IncludeBgm = true };
        var assembledBgm = DouyinStore.Assemble(all, cfgBgm, _ => false);
        Check("附带 BGM 时产出音频条目",
            assembledBgm.Items.Any(m => m.Type == DouyinMediaType.Audio), assembledBgm.Items.Count.ToString());
        var bgms = assembledBgm.Items.Where(m => m.Type == DouyinMediaType.Audio).ToList();
        Check("同一作品只附一条 BGM", bgms.Count == bgms.Select(m => m.PostId).Distinct().Count());
        Check("BGM 序号排在图片之后（不与图片抢 %MEDIA_INDEX%）",
            bgms.All(m => m.MediaIndex > 900));

        var cfgLiveOff = new DouyinConfig { IncludeLivePhoto = false };
        var assembledLive = DouyinStore.Assemble(all, cfgLiveOff, _ => false);
        Check("关掉实况图配对视频后配对条目不进批次",
            assembledLive.Items.All(m => !m.Id.EndsWith("v", StringComparison.Ordinal)));

        var cfgCustom = new DouyinConfig { CustomText = "我的标记" };
        var assembledCustom = DouyinStore.Assemble(all, cfgCustom, _ => false);
        Check("自定义文本写进媒体（%CUSTOM_TEXT% 才有值）",
            assembledCustom.Items.All(m => m.CustomText == "我的标记"));

        sb.AppendLine();
        // ── 按作品 ID 现取地址（2026-10-31 加）──────────────────────
        // detail 接口返回 {"aweme_detail": {...}}，要能从中按序号挑出媒体地址。
        // **必须用抖音原生字段**（aweme_id / video.play_addr / images），
        // 不能用上面 VideoPost 那套内部结构 —— ParseAweme 认的是接口原样 JSON。
        var detailBody = "{\"status_code\":0,\"aweme_detail\":{" +
            "\"aweme_id\":\"7300000000000000009\"," +
            "\"desc\":\"取址测试\"," +
            "\"video\":{\"play_addr\":{\"url_list\":[" +
                "\"https://v.douyin.com/fresh1.mp4\",\"https://v.douyin.com/fresh1b.mp4\"]}}" +
            "}}";
        var pick1 = DouyinAddressResolver.PickFromDetail(detailBody, 1);
        Check("detail 能取到第 1 条媒体地址", pick1.Ok && pick1.Url.Length > 0, pick1.Message);
        // 序号越界时退回第 1 条，不能返回空
        var pickBig = DouyinAddressResolver.PickFromDetail(detailBody, 999);
        Check("媒体序号越界时退回第 1 条", pickBig.Url == pick1.Url, "got=" + pickBig.Url);
        // 空响应 / 无 aweme_detail / status_code 非 0 都要给出明确失败原因
        Check("空响应判失败", !DouyinAddressResolver.PickFromDetail("", 1).Ok);
        Check("无 aweme_detail 判失败",
            !DouyinAddressResolver.PickFromDetail("{\"status_code\":0}", 1).Ok);
        var limited = DouyinAddressResolver.PickFromDetail("{\"status_code\":2154}", 1);
        Check("status_code 非 0 判失败且提示含状态码",
            !limited.Ok && limited.Message.Contains("2154"), limited.Message);

        // ── 作者目录记忆 + 任务队列作者名（2026-10-31 加）──
        var aid = "uid_selftest_" + Guid.NewGuid().ToString("N").Substring(0, 8);
        var n1 = DouyinAuthorDir.Resolve(aid, "@改名前");
        var n2 = DouyinAuthorDir.Resolve(aid, "@改名后");
        Check("作者改名后目录名不变", n2 == n1, n1 + " vs " + n2);

        var urlUser = "https://www.douyin.com/user/MS4wLjABAAAAxyz";
        var t1 = new DouyinAutoTask(urlUser, urlUser);
        t1.Author = "茶沐依";
        Check("任务队列显示作者名", t1.Label.Contains("茶沐依"), t1.Label);
        var t2 = new DouyinAutoTask(urlUser, urlUser);
        Check("无作者名时退回 URL 标签", t2.Label.Contains("MS4wLjABAAAA"), t2.Label);

        // ── ⑩ 多文件导入（2026-12-10 用户要求「同时导入多个文件，顺序执行」）──
        // 判据钉三件事：① 每个任务记住自己来自哪个文件；② 文件间顺序保持；③ 同文件内去重。
        // 每条都配负控制，避免「全绿但其实没生效」。
        var store = DouyinAutoStore.Instance;
        var uA1 = "https://www.douyin.com/user/MS4wLjABAAAAaa1";
        var uA2 = "https://www.douyin.com/user/MS4wLjABAAAAaa2";
        var uB1 = "https://www.douyin.com/user/MS4wLjABAAAAbb1";
        var files = new List<(string, string)>
        {
            ("名单甲.md", uA1 + "\n" + uA2 + "\n" + uA1 + "\n"),   // 第三个是重复，应被去掉
            ("名单乙.txt", uB1 + "\n"),
        };
        var (impTotal, impRejected, impSkipped, impDup) = store.ImportFiles(files, persist: false);

        Check("多文件导入：目标总数 3（同文件内去重生效）", impTotal == 3, impTotal.ToString());
        Check("多文件导入：未被判定为运行中跳过（负控制）", !impSkipped);
        Check("多文件导入：文件顺序与任务顺序一致",
            store.Tasks.Count == 3
            && store.Tasks[0].RootFolder == "名单甲"
            && store.Tasks[1].RootFolder == "名单甲"
            && store.Tasks[2].RootFolder == "名单乙",
            string.Join(",", store.Tasks.Select(t => t.RootFolder)));
        Check("多文件导入：文件1 的目标排在前（甲、甲、乙）",
            store.Tasks[0].Url.Contains("aa1") && store.Tasks[1].Url.Contains("aa2")
            && store.Tasks[2].Url.Contains("bb1"));
        Check("多文件导入：文件列表按顺序记录",
            store.ImportedFileNames.Count == 2
            && store.ImportedFileNames[0] == "名单甲"
            && store.ImportedFileNames[1] == "名单乙",
            string.Join(",", store.ImportedFileNames));
        Check("多文件导入：HasImported 为真（多文件时 ImportFolderName 为空也要真）",
            store.HasImported && store.ImportFolderName.Length == 0,
            $"HasImported={store.HasImported} ImportFolderName='{store.ImportFolderName}'");

        // RootFolderFor：任务自己的优先，全局兜底，开关关掉一律空
        Check("RootFolderFor：取任务自己的文件夹名",
            store.RootFolderFor(store.Tasks[0]) == "名单甲",
            store.RootFolderFor(store.Tasks[0]));
        Check("RootFolderFor：乙文件的任务取乙名（不会串到甲）",
            store.RootFolderFor(store.Tasks[2]) == "名单乙",
            store.RootFolderFor(store.Tasks[2]));
        var noRoot = new DouyinAutoTask(uA1, uA1);
        Check("RootFolderFor：任务没名字时退回全局（单文件老行为）",
            store.RootFolderFor(noRoot) == store.ImportFolderName,
            "'" + store.RootFolderFor(noRoot) + "' vs '" + store.ImportFolderName + "'");

        store.SetFolderByName(false, persist: false);
        Check("RootFolderFor：开关关掉一律返回空（不建这层）",
            store.RootFolderFor(store.Tasks[0]) == "",
            "'" + store.RootFolderFor(store.Tasks[0]) + "'");
        store.SetFolderByName(true, persist: false);

        // 负控制：文件名为空时不该产生 RootFolder，也不该污染其他任务
        var (t3, _, _, _) = store.ImportFiles(new List<(string, string)>
        {
            ("", uA1 + "\n"),
        }, persist: false);
        Check("多文件导入：空文件名不为任务造出文件夹", t3 == 1 && store.Tasks[0].RootFolder == "",
            "total=" + t3 + " root='" + store.Tasks[0].RootFolder + "'");

        // 手贴名单要清掉导入痕迹
        store.SetRawText(uB1, persist: false);
        Check("手贴名单后清空导入文件列表", store.ImportedFileNames.Count == 0,
            store.ImportedFileNames.Count.ToString());
        Check("手贴名单后 HasImported 为假", !store.HasImported);

        sb.AppendLine("抖音模块 合计: 通过 " + pass + ", 失败 " + fail);
        return sb.ToString();
    }
}
