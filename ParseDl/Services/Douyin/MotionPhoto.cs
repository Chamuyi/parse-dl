using System;
using System.IO;
using System.Text;

namespace ParseDl.Services.Douyin;

/// <summary>
/// 把「静态图 + 配对视频」合成**小米/安卓的动态照片（Motion Photo）**。
///
/// ### 背景（2026-10-27 用户需求）
/// 用户是小米手机，说「手机拍出来是 jpg 格式的」—— 这正是小米动态照片的形态：
/// **一个 .jpg 文件，末尾内嵌一段 mp4**，相册按 XMP 里的偏移量把视频抠出来播放。
/// 在普通看图软件里它就是一张静态照片，在支持的相册里它会动。
///
/// ### 为什么不需要 ffmpeg 重编码
/// 抖音下发的本来就是「jpg + mp4」两条流，而 Motion Photo 的构造方式恰好是
/// **把 mp4 原样附加在 jpg 后面**。所以这一步是纯字节搬运 + 写一段 XMP，
/// 不涉及任何编解码 —— 项目里那个精简版 ffmpeg（没有 h264/webp 编码器）也不影响。
///
/// ### 文件布局（Google Motion Photo / 小米动态照片标准）
/// <code>
/// [SOI ... APP1(XMP) ... 图像数据 ... EOI] [MP4 完整字节]
///                ^ 主图（含 EOI）            ^ 视频追加在最后
/// </code>
/// XMP 里的 <c>Item:Length</c> 告诉相册：视频有多长、紧跟在哪个偏移之后。
/// 注意：**EOI 属于主图，必须留在视频之前**。官方规范写明主图长度由「按 MIME 解析
/// JPEG 直到 EOI」确定，视频紧跟在主图之后；把 EOI 挪到文件最末尾会让相册
/// 无法确定主图边界，从而当成普通静态 JPEG（2026-10-30 实测：小米相册不识别）。
///
/// ### 判据
/// 合成后用普通图片查看器打开：应显示静态图、不报错；用小米相册/Google 相册打开：
/// 应能播放那段视频。
/// </summary>
public static class MotionPhoto
{
    /// <summary>
    /// <summary>
    /// XMP 模板 —— 三套字段同时写，最大化兼容（2026-10-30 依真机样本修正）。
    ///
    /// 参照用户手机实拍动态照片 F:\小米互传\1793369425221.jpg，它的 XMP 里有：
    ///   ① 小米私有命名空间 XMPMeta（http://ns.xiaomi.com/photos/1.0/camera/），
    ///      值是一段 <video_madrid_image .../> —— 小米相册很可能按这个判据认动态照片；
    ///   ② 新标准 GCamera:MotionPhoto + Container:Directory（Primary 项**不写 Length**，
    ///      主图长度由「按 MIME 解析 JPEG 直到 EOI」确定；视频项必须写 Length）；
    /// 另补 ③ 旧标准 GCamera:MicroVideo 系列，兼容 HyperOS 3 之前的机型。
    /// </summary>
    private const string XmpTemplate =
        "<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>" +
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"ParseDl\">" +
        "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
        "<rdf:Description rdf:about=\"\" " +
        "xmlns:XMPMeta=\"http://ns.xiaomi.com/photos/1.0/camera/\" " +
        "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" " +
        "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" " +
        "xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" " +
        "XMPMeta:XMPMeta=\"&lt;?xml version=&apos;1.0&apos; encoding=&apos;UTF-8&apos; standalone=&apos;yes&apos; ?&gt;" +
        "&lt;video_madrid_image type=&quot;701&quot; offset=&quot;0&quot; length=&quot;{1}&quot; " +
        "width=&quot;0&quot; height=&quot;0&quot; paddingx=&quot;0&quot; paddingy=&quot;0&quot; " +
        "location_enabled=&quot;0&quot; time_enabled=&quot;0&quot; dark=&quot;0&quot; /&gt;\" " +
        "GCamera:MotionPhoto=\"1\" " +
        "GCamera:MotionPhotoVersion=\"1\" " +
        "GCamera:MotionPhotoPresentationTimestampUs=\"0\">" +
        "<GCamera:MicroVideo>1</GCamera:MicroVideo>" +
        "<GCamera:MicroVideoVersion>1</GCamera:MicroVideoVersion>" +
        "<GCamera:MicroVideoOffset>{1}</GCamera:MicroVideoOffset>" +
        "<GCamera:MicroVideoPresentationTimestampUs>0</GCamera:MicroVideoPresentationTimestampUs>" +
        "<Container:Directory><rdf:Seq>" +
        "<rdf:li rdf:parseType=\"Resource\">" +
        "<Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\"/>" +
        "</rdf:li>" +
        "<rdf:li rdf:parseType=\"Resource\">" +
        "<Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" " +
        "Item:Length=\"{1}\" Item:Padding=\"0\"/>" +
        "</rdf:li>" +
        "</rdf:Seq></Container:Directory>" +
        "</rdf:Description></rdf:RDF></x:xmpmeta>" +
        "<?xpacket end=\"w\"?>";

    /// <summary>
    /// 合成一张 Motion Photo。
    /// </summary>
    /// <param name="imagePath">静态图（jpg/jpeg）路径。</param>
    /// <param name="videoPath">配对视频（mp4）路径。</param>
    /// <param name="outputPath">输出路径（.jpg）。</param>
    /// <returns>成功返回 true；图片不是 JPEG、或视频为空时返回 false。</returns>
    public static bool Combine(string imagePath, string videoPath, string outputPath,
        out string message)
    {
        message = "";
        try
        {
            if (!File.Exists(imagePath)) { message = "静态图不存在：" + imagePath; return false; }
            if (!File.Exists(videoPath)) { message = "配对视频不存在：" + videoPath; return false; }

            var img = File.ReadAllBytes(imagePath);
            var vid = File.ReadAllBytes(videoPath);
            if (vid.Length == 0) { message = "配对视频是空文件"; return false; }

            // 只处理 JPEG。抖音的图片也可能是 webp/heic —— 那些要转成 jpg 才能做
            // 小米动态照片（相册只认 jpg），这类我们**明确拒绝**而不是硬拼一个坏文件。
            if (!IsJpeg(img))
            {
                message = "静态图不是 JPEG（可能是 webp/heic），无法合成小米动态照片";
                return false;
            }

            // 1) 拆出「主图」：SOI..EOI 之前的全部字节
            var mainEnd = FindEoi(img);
            if (mainEnd < 0) { message = "JPEG 结构异常：找不到 EOI 结束标记"; return false; }

            var main = new byte[mainEnd];
            Array.Copy(img, 0, main, 0, mainEnd);

            // 2) 往主图里插 XMP（APP1 段）。插在 SOI 之后就够，相册能扫到。
            //    长度要等最终排布定下来才能填，所以先把 XMP 里两个 Length 占位。
            //    这里主图长度 = main.Length + xmp段长度，先算 xmp 段本身长度。
            // XMP 段长度会随主图长度变化（模板里有长度字段），需要迭代到稳定：
            // 先生成一次拿到段长，再用「主图原始长度 + 该段长」重新生成。
            // 主图最终长度 = 原 main 长度 + XMP 段长 + 2（EOI 两字节）。
            var xmpBytes = BuildApp1(Encoding.UTF8.GetBytes(string.Format(XmpTemplate, main.Length + 2, vid.Length)));
            var mainWithXmpLen = main.Length + xmpBytes.Length + 2;   // +2 = 主图 EOI
            var finalXmp = BuildApp1(
                Encoding.UTF8.GetBytes(string.Format(XmpTemplate, mainWithXmpLen, vid.Length)));

            // 3) 拼：SOI + [原有 APP0/EXIF 段] + XMP + 主图其余 + EOI + MP4
            //
            // **XMP 插在原有 APP0/EXIF 之后，不是紧贴 SOI**（2026-10-30 依真机样本修正）。
            // 对照用户手机实拍样本 F:\小米互传\1793369425221.jpg 的段顺序：
            //   SOI, APP1(Exif), APP1(XMP), APP5, APP2(ICC), ... SOS, 图像数据, EOI, MP4
            // 即 XMP 排在 EXIF 之后。原实现把 XMP 塞在 SOI 与 APP0 之间，
            // 顺序与真机不符 —— 这是「Windows 能播、小米相册不认」的可疑差异之一。
            // 注意：**EXIF 段必须原样保留**，相册要靠它读取拍摄信息。
            var app1End = FindAfterLeadingAppSegments(main);
            using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
            fs.Write(main, 0, app1End);               // SOI + APP0/APP1(EXIF) 等前导段
            fs.Write(finalXmp, 0, finalXmp.Length);   // XMP 段排在它们之后
            fs.Write(main, app1End, main.Length - app1End);  // 其余（到 EOI 之前）
            fs.WriteByte(0xFF);                       // **EOI 属于主图**，必须在视频之前
            fs.WriteByte(0xD9);
            fs.Write(vid, 0, vid.Length);             // 视频追加在主图 EOI 之后（最末尾）
            fs.Flush();

            message = "已合成：" + Path.GetFileName(outputPath) +
                      "（图 " + (main.Length / 1024) + "KB + 视频 " + (vid.Length / 1024) + "KB）";
            return true;
        }
        catch (Exception ex)
        {
            message = "合成失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>把 XMP 包进 JPEG 的 APP1 段（FFE1 + 长度 + "http://ns.adobe.com/xap/1.0/\u0000" + XMP）。</summary>
    private static byte[] BuildApp1(byte[] xmp)
    {
        var ns = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/");
        var payload = new byte[ns.Length + 1 + xmp.Length];
        Array.Copy(ns, 0, payload, 0, ns.Length);
        payload[ns.Length] = 0;                       // 命名空间后的 NUL 分隔符
        Array.Copy(xmp, 0, payload, ns.Length + 1, xmp.Length);

        // 段长度含它自己的 2 字节，不含标记 FFE1（2 字节）
        var segLen = payload.Length + 2;
        var buf = new byte[2 + segLen];
        buf[0] = 0xFF;
        buf[1] = 0xE1;
        buf[2] = (byte)(segLen >> 8);
        buf[3] = (byte)(segLen & 0xFF);
        Array.Copy(payload, 0, buf, 4, payload.Length);
        return buf;
    }

    /// <summary>是不是 JPEG（SOI = FFD8）。</summary>
    /// <summary>
    /// 返回「前导 APPn 段结束」的下标 —— XMP 要插在这个位置（与真机样本的段顺序一致）。
    ///
    /// 真机样本 F:\小米互传\1793369425221.jpg 的段顺序是：
    ///   SOI, APP1(Exif, 8.9KB), APP1(XMP), APP5, APP2(ICC), APP3, APP4, ... SOS
    /// 也就是 XMP 紧跟在 EXIF 后面。原实现把 XMP 插在 SOI 与 APP0 之间，顺序不同。
    ///
    /// 这里跳过 SOI 之后**连续**的 APPn 段（FFE0..FFEF），返回第一个非 APPn 段的起点。
    /// 找不到合适位置时退回 2（即紧跟 SOI），保证不会写坏文件。
    /// </summary>
    private static int FindAfterLeadingAppSegments(byte[] jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return 2;
        var pos = 2;
        while (pos + 4 <= jpeg.Length)
        {
            if (jpeg[pos] != 0xFF) break;
            var marker = jpeg[pos + 1];
            if (marker < 0xE0 || marker > 0xEF) break;   // 只吃 APPn
            var segLen = (jpeg[pos + 2] << 8) | jpeg[pos + 3];
            if (segLen < 2 || pos + 2 + segLen > jpeg.Length) break;
            pos += 2 + segLen;
        }
        return pos;
    }

    public static bool IsJpeg(byte[] data)
        => data.Length > 2 && data[0] == 0xFF && data[1] == 0xD8;

    /// <summary>找最后一个 EOI（FFD9）的位置，返回它的下标；找不到返回 -1。</summary>
    private static int FindEoi(byte[] data)
    {
        for (var i = data.Length - 2; i >= 2; i--)
            if (data[i] == 0xFF && data[i + 1] == 0xD9) return i;
        return -1;
    }

    /// <summary>
    /// 离线自测：合成结果的结构是否正确（不依赖真实网络数据）。
    /// 造一张最小 JPEG + 一段最小 MP4，合成后逐项检查字节布局。
    /// </summary>
    public static string SelfTest()
    {
        var sb = new System.Text.StringBuilder();
        var dir = Path.Combine(AppPaths.DataDir, "mp_test");
        Directory.CreateDirectory(dir);
        var imgPath = Path.Combine(dir, "a.jpg");
        var vidPath = Path.Combine(dir, "a.mp4");
        var outPath = Path.Combine(dir, "out.jpg");

        // 造一张结构合法的最小 JPEG：SOI + APP0(JFIF) + 少量数据 + EOI
        var jpg = new byte[]
        {
            0xFF, 0xD8,                         // SOI
            0xFF, 0xE0, 0x00, 0x10,             // APP0 + 长度 16
            (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00,
            0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
            0x11, 0x22, 0x33, 0x44, 0x55,       // 假的图像数据
            0xFF, 0xD9                           // EOI
        };
        File.WriteAllBytes(imgPath, jpg);

        // 造一段最小 MP4：ftyp box
        var mp4 = new byte[]
        {
            0x00, 0x00, 0x00, 0x18,             // box size 24
            (byte)'f', (byte)'t', (byte)'y', (byte)'p',
            (byte)'m', (byte)'p', (byte)'4', (byte)'2',
            0x00, 0x00, 0x00, 0x00,
            (byte)'m', (byte)'p', (byte)'4', (byte)'2',
            (byte)'i', (byte)'s', (byte)'o', (byte)'m'
        };
        File.WriteAllBytes(vidPath, mp4);

        var ok = Combine(imgPath, vidPath, outPath, out var msg);
        sb.AppendLine("[合成] " + ok + "  " + msg);

        var outBytes = File.ReadAllBytes(outPath);
        sb.AppendLine("[结构] 输出 " + outBytes.Length + " 字节（图 " + jpg.Length +
            " + 视频 " + mp4.Length + " + XMP + 2）");

        // ① 开头是 SOI
        sb.AppendLine("[结构] 开头是 SOI(FFD8)：" +
            (outBytes[0] == 0xFF && outBytes[1] == 0xD8 ? "OK" : "FAIL"));
        // ①b XMP 排在**前导 APP 段之后**，不是紧贴 SOI（2026-10-30 依真机样本修正：
        //     真机段顺序是 SOI, APP1(Exif), APP1(XMP), …）。
        //     同时钉住「SOI 后第一个段仍是 APP0(JFIF)」—— XMP 若被塞回 SOI 与 APP0 之间会判红。
        var xmpPos = IndexOfBytes(outBytes, Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/"));
        var firstSegIsApp0 = outBytes[2] == 0xFF && outBytes[3] == 0xE0;
        var xmpBearsApp1 = xmpPos > 6
            && outBytes[xmpPos - 4] == 0xFF && outBytes[xmpPos - 3] == 0xE1;
        sb.AppendLine("[结构] XMP 在前导 APP 段之后(FFE1)： " +
            (firstSegIsApp0 && xmpBearsApp1 ? "OK" : "FAIL") +
            "  (首个段 APP0=" + firstSegIsApp0 + "，XMP 偏移 " + xmpPos + ")");
        // ② 主图 EOI 必须在视频之前 —— 视频追加在最末尾（2026-10-30 起），
        //     所以文件末尾**不是** EOI，而是 MP4 数据。
        var eoiPos = LastIndexOfBytes(outBytes, new byte[] { 0xFF, 0xD9 });
        var tailIsVideo = !(outBytes[^2] == 0xFF && outBytes[^1] == 0xD9);
        sb.AppendLine("[结构] EOI 在视频之前、末尾是视频：" +
            (eoiPos > 0 && eoiPos < outBytes.Length - 2 && tailIsVideo ? "OK" : "FAIL") +
            "  (EOI 偏移 " + eoiPos + " / 总长 " + outBytes.Length + ")");
        // ③ 含 XMP 命名空间
        var text = Encoding.UTF8.GetString(outBytes);
        sb.AppendLine("[结构] 含 XMP 命名空间：" +
            (text.Contains("http://ns.adobe.com/xap/1.0/") ? "OK" : "FAIL"));
        sb.AppendLine("[结构] 含 MotionPhoto=1：" +
            (text.Contains("MotionPhoto") ? "OK" : "FAIL"));
        sb.AppendLine("[结构] 含 Container:Directory：" +
            (text.Contains("Container:Directory") ? "OK" : "FAIL"));
        // ④ 视频字节确实在文件里（按 ftyp 搜）
        var ftyp = Encoding.ASCII.GetBytes("ftyp");
        var found = false;
        for (var i = 0; i < outBytes.Length - 4; i++)
        {
            if (outBytes[i] == ftyp[0] && outBytes[i+1] == ftyp[1] &&
                outBytes[i+2] == ftyp[2] && outBytes[i+3] == ftyp[3]) { found = true; break; }
        }
        sb.AppendLine("[结构] 视频 ftyp 在文件内：" + (found ? "OK" : "FAIL"));

        // ⑤ 负例：非 JPEG 应被拒绝
        var badPath = Path.Combine(dir, "b.webp");
        File.WriteAllBytes(badPath, new byte[] { 0x52, 0x49, 0x46, 0x46, 0x00, 0x00 });
        var badOk = Combine(badPath, vidPath, Path.Combine(dir, "bad.jpg"), out var badMsg);
        sb.AppendLine("[负例] 非 JPEG 被拒：" + (!badOk ? "OK" : "FAIL") + "  " + badMsg);

        return sb.ToString();
    }

    /// <summary>在字节数组里找子序列，返回首个下标；找不到 -1。自测判据专用（不复用实现里的查找函数）。</summary>
    private static int IndexOfBytes(byte[] hay, byte[] needle)
    {
        if (needle.Length == 0) return 0;
        for (var i = 0; i + needle.Length <= hay.Length; i++)
        {
            var hit = true;
            for (var k = 0; k < needle.Length; k++)
                if (hay[i + k] != needle[k]) { hit = false; break; }
            if (hit) return i;
        }
        return -1;
    }

    /// <summary>在字节数组里找子序列，返回最后一个下标；找不到 -1。自测判据专用。</summary>
    private static int LastIndexOfBytes(byte[] hay, byte[] needle)
    {
        if (needle.Length == 0) return hay.Length;
        for (var i = hay.Length - needle.Length; i >= 0; i--)
        {
            var hit = true;
            for (var k = 0; k < needle.Length; k++)
                if (hay[i + k] != needle[k]) { hit = false; break; }
            if (hit) return i;
        }
        return -1;
    }

    /// <summary>
    /// 下载完成后自动配对合成（由 DownloadStore 的完成钩子调用）。
    ///
    /// **图片与视频是两套独立开关**（用户 2026-10-27）：图片没下 → 这里配不上对、
    /// 直接返回（不合成）；视频没下 → 同样返回。不会为了合成去补下用户没要的东西。
    ///
    /// 配对规则：抖音实况图的静态图与配对视频**共用同一个序号后缀**，
    /// 视频名以 <c>v</c> 结尾（如 <c>xxx_2.jpg</c> ↔ <c>xxx_2v.mp4</c>）。
    /// 这里按这个约定找配对文件，合成出 <c>xxx_2.jpg</c>（覆盖原图，原图备份为 .orig.jpg）。
    ///
    /// 只在开关打开时做；配不上对（普通图集/普通视频）立刻返回，不影响其他下载。
    /// </summary>
    public static void TryPairOnComplete(string filePath)
    {
        try
        {
            if (!DouyinSettings.Current.LivePhotoAsMotionPhoto) return;
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;

            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext is not (".jpg" or ".jpeg")) return;

            var dir = Path.GetDirectoryName(filePath) ?? "";
            var name = Path.GetFileNameWithoutExtension(filePath);

            // 静态图 xxx_2.jpg → 配对视频 xxx_2v.mp4（也容忍 .mov）
            string? video = null;
            foreach (var ve in new[] { ".mp4", ".mov" })
            {
                var cand = Path.Combine(dir, name + "v" + ve);
                if (File.Exists(cand)) { video = cand; break; }
            }
            if (video is null) return;

            var backup = Path.Combine(dir, name + ".orig.jpg");
            if (!File.Exists(backup)) File.Copy(filePath, backup, overwrite: false);

            if (Combine(filePath, video, filePath, out var msg))
            {
                Aria2Engine.Log("[动态照片] " + msg);
                // 合成成功后删掉单独的配对视频（用户要的是「一个文件」）
                try { File.Delete(video); } catch { }
            }
            else
            {
                Aria2Engine.Log("[动态照片] 跳过 " + Path.GetFileName(filePath) + "：" + msg);
            }
        }
        catch (Exception ex)
        {
            Aria2Engine.Log("[动态照片] 异常：" + ex.Message);
        }
    }

    /// <summary>
    /// 按目录整批配对合成 —— **与下载完成顺序无关**。
    ///
    /// 为什么必须有（2026-10-30 实测）：TryPairOnComplete 只在「某一个文件刚下完」
    /// 那一刻跑一次，而实况图的静态图与配对视频是两条独立任务、完成先后不定。
    /// 视频若后到，图片那次钩子早已返回，之后再没有任何东西来合成 ——
    /// 实测目录里 xxx_2.jpg 与 xxx_2v.mp4 明明并存，却永远不合并。
    ///
    /// 改为每个完成事件都扫一次本目录：谁最后完成，谁这一次必定能配成。
    /// 幂等：合成成功后配对视频被删掉，下次再扫自然配不上。
    /// </summary>
    public static int TryPairOnDirectory(string dir)
    {
        var done = 0;
        try
        {
            if (!DouyinSettings.Current.LivePhotoAsMotionPhoto) return 0;
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;

            string[] videos;
            try { videos = Directory.GetFiles(dir, "*v.mp4"); } catch { return 0; }

            foreach (var vid in videos)
            {
                try
                {
                    var name = Path.GetFileNameWithoutExtension(vid);
                    if (name.Length < 2 || !name.EndsWith("v", StringComparison.Ordinal)) continue;
                    var baseName = name.Substring(0, name.Length - 1);
                    var image = Path.Combine(dir, baseName + ".jpg");
                    if (!File.Exists(image)) continue;

                    var backup = Path.Combine(dir, baseName + ".orig.jpg");
                    if (!File.Exists(backup)) File.Copy(image, backup, overwrite: false);

                    // **输出名必须带 MP 标记**（官方 Motion Photo 规范要求）：
                    //   文件名需匹配  ^([^\s/\\][^/\\]*MP)\.(JPG|jpg|JPEG|jpeg)$
                    //   否则「Readers may ignore the XMP metadata, the appended video file」
                    //   —— 实测小米相册按这个判据直接当普通 JPEG 显示，视频根本不播。
                    //   所以 xxx_0.jpg -> xxx_0MP.jpg。
                    var outName = Path.Combine(dir, baseName + "MP.jpg");
                    if (Combine(image, vid, outName, out var msg))
                    {
                        Aria2Engine.Log("[动态照片] 合成 " + Path.GetFileName(outName) + " <- " + msg);
                        try { if (!string.Equals(outName, image, StringComparison.OrdinalIgnoreCase)) File.Delete(image); } catch { }
                        // **不删配对视频**（2026-10-30 用户报「配套视频没有下载出来」）：
                        // 原来合成成功后把 xxx_Nv.mp4 删掉，用户就看不到那段视频了。
                        // 合成只是「多给一个能播的动态图」，不该消费源文件。
                        // 重命名成 _live.mp4 以便和普通视频区分，同时留作证据。
                        try
                        {
                            var keep = Path.Combine(dir, baseName + "_live.mp4");
                            if (!string.Equals(vid, keep, StringComparison.OrdinalIgnoreCase))
                            {
                                if (File.Exists(keep)) File.Delete(keep);
                                File.Move(vid, keep);
                            }
                        }
                        catch { }
                        done++;
                    }
                    else
                    {
                        Aria2Engine.Log("[动态照片] 跳过 " + Path.GetFileName(image) + "：" + msg);
                    }
                }
                catch (Exception ex) { Aria2Engine.Log("[动态照片] 单个配对异常：" + ex.Message); }
            }
        }
        catch (Exception ex) { Aria2Engine.Log("[动态照片] 目录扫描异常：" + ex.Message); }
        return done;
    }

}
