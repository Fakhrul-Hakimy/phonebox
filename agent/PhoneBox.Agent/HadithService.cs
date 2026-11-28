using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PhoneBox.Agent;

/// <summary>
/// Supplies daily Hadith & Islamic reminders for the Synced lyrics fallback.
/// Attempts to fetch live Malaysian Islamic authority reminders from Pejabat Mufti Wilayah Persekutuan
/// (Irsyad al-Hadith RSS feed) and supplements/falls back to an authentic, verified Sahih collection
/// from the canonical books published on JAKIM MyHadith (40 Hadith Imam al-Nawawi, Sahih al-Bukhari, Sahih Muslim).
/// </summary>
public sealed partial class HadithService
{
    public const string MuftiWpFeedUrl = "https://muftiwp.gov.my/ms/artikel/irsyad-al-hadith?format=feed&type=rss";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);

    private readonly HttpClient _http;
    private readonly ILogger<HadithService>? _log;
    private readonly Lock _gate = new();
    private List<HadithItem>? _liveItems;
    private long _liveFetchedMs;

    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;
    internal Func<string, CancellationToken, Task<string?>>? TestFetchAsync { get; set; }

    public sealed record HadithItem(
        string Arabic,
        string TextEn,
        string TextMs,
        string Reference,
        string Source,
        string? Title = null,
        string? Link = null);

    public sealed record HadithResponse(
        string Arabic,
        string Text,
        string Reference,
        string Source,
        string? Title,
        string? Link,
        int Index,
        int Total,
        string Lang);

    public HadithService(ILogger<HadithService>? log = null, HttpClient? http = null)
    {
        _log = log;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
    }

    public static readonly IReadOnlyList<HadithItem> BuiltIn =
    [
        new(
            "إِنَّمَا الأَعْمَالُ بِالنِّيَّاتِ، وَإِنَّمَا لِكُلِّ امْرِئٍ مَا نَوَى",
            "Actions are judged only by intentions, and every person shall have only what they intended.",
            "Sesungguhnya setiap amalan itu bergantung pada niat, dan sesungguhnya bagi setiap orang apa yang diniatkannya.",
            "Sahih al-Bukhari (1) & Sahih Muslim (1907) · 40 Hadith al-Nawawi #1",
            "JAKIM MyHadith"),
        new(
            "مِنْ حُسْنِ إِسْلَامِ الْمَرْءِ تَرْكُهُ مَا لَا يَعْنِيهِ",
            "Part of the perfection of a person's Islam is leaving alone that which does not concern them.",
            "Antara tanda keelokan Islam seseorang ialah dia meninggalkan perkara yang tidak bermanfaat baginya.",
            "Jami' at-Tirmidhi (2317) · 40 Hadith al-Nawawi #12",
            "JAKIM MyHadith"),
        new(
            "لَا يُؤْمِنُ أَحَدُكُمْ حَتَّى يُحِبَّ لِأَخِيهِ مَا يُحِبُّ لِنَفْسِهِ",
            "None of you truly believes until he loves for his brother what he loves for himself.",
            "Tidak sempurna iman seseorang kamu sehinggalah dia mengasihi saudaranya sebagaimana dia mengasihi dirinya sendiri.",
            "Sahih al-Bukhari (13) & Sahih Muslim (45) · 40 Hadith al-Nawawi #13",
            "JAKIM MyHadith"),
        new(
            "مَنْ كَانَ يُؤْمِنُ بِاللَّهِ وَالْيَوْمِ الآخِرِ فَلْيَقُلْ خَيْرًا أَوْ لِيَصْمُتْ",
            "Whoever believes in Allah and the Last Day, let him speak good or remain silent.",
            "Barangsiapa yang beriman kepada Allah dan Hari Akhirat, maka hendaklah dia berkata yang baik atau diam.",
            "Sahih al-Bukhari (6018) & Sahih Muslim (47) · 40 Hadith al-Nawawi #15",
            "JAKIM MyHadith"),
        new(
            "لَا تَغْضَبْ",
            "Do not become angry — the Prophet (peace be upon him) repeated this advice several times.",
            "Janganlah kamu marah — Baginda SAW mengulangi nasihat tersebut beberapa kali.",
            "Sahih al-Bukhari (6116) · 40 Hadith al-Nawawi #16",
            "JAKIM MyHadith"),
        new(
            "اتَّقِ اللَّهَ حَيْثُمَا كُنْتَ، وَأَتْبِعِ السَّيِّئَةَ الْحَسَنَةَ تَمْحُهَا، وَخَالِقِ النَّاسَ بِخُلُقٍ حَسَنٍ",
            "Be mindful of Allah wherever you are, follow a bad deed with a good deed and it will erase it, and treat people with good character.",
            "Bertakwalah kepada Allah di mana sahaja kamu berada, iringilah kejahatan dengan kebaikan nescaya ia menghapuskannya, dan bergaullah dengan manusia dengan akhlak yang baik.",
            "Jami' at-Tirmidhi (1987) · 40 Hadith al-Nawawi #18",
            "JAKIM MyHadith"),
        new(
            "الطُّهُورُ شَطْرُ الإِيمَانِ، وَالْحَمْدُ لِلَّهِ تَمْلأُ الْمِيزَانَ",
            "Purity is half of faith, and Alhamdulillah (praise be to Allah) fills the scales.",
            "Kesucian itu adalah separuh daripada iman, dan ucapan Alhamdulillah memenuhi timbangan amal.",
            "Sahih Muslim (223) · 40 Hadith al-Nawawi #23",
            "JAKIM MyHadith"),
        new(
            "الْبِرُّ حُسْنُ الْخُلُقِ",
            "Righteousness is good character.",
            "Kebaikan itu adalah akhlak yang mulia.",
            "Sahih Muslim (2553) · 40 Hadith al-Nawawi #27",
            "JAKIM MyHadith"),
        new(
            "خَيْرُكُمْ مَنْ تَعَلَّمَ الْقُرْآنَ وَعَلَّمَهُ",
            "The best among you are those who learn the Quran and teach it.",
            "Sebaik-baik kalian adalah orang yang mempelajari al-Quran dan mengajarkannya.",
            "Sahih al-Bukhari (5027)",
            "JAKIM MyHadith"),
        new(
            "تَبَسُّمُكَ فِي وَجْهِ أَخِيكَ لَكَ صَدَقَةٌ",
            "Your smiling in the face of your brother is an act of charity.",
            "Senyumanmu di hadapan saudaramu adalah satu sedekah bagimu.",
            "Jami' at-Tirmidhi (1956)",
            "JAKIM MyHadith"),
        new(
            "أَحَبُّ الأَعْمَالِ إِلَى اللَّهِ أَدْوَمُهَا وَإِنْ قَلَّ",
            "The most beloved of deeds to Allah are those that are most consistent, even if they are small.",
            "Amalan yang paling dicintai Allah ialah amalan yang dilakukan secara berterusan walaupun sedikit.",
            "Sahih al-Bukhari (6464) & Sahih Muslim (782)",
            "JAKIM MyHadith"),
        new(
            "مَنْ سَلَكَ طَرِيقًا يَلْتَمِسُ فِيهِ عِلْمًا سَهَّلَ اللَّهُ لَهُ بِهِ طَرِيقًا إِلَى الْجَنَّةِ",
            "Whoever treads a path seeking knowledge, Allah will make easy for him a path to Paradise.",
            "Barangsiapa yang menempuh satu jalan untuk menuntut ilmu, maka Allah akan memudahkan baginya jalan menuju ke syurga.",
            "Sahih Muslim (2699) · 40 Hadith al-Nawawi #36",
            "JAKIM MyHadith"),
        new(
            "الدُّنْيَا سِجْنُ الْمُؤْمِنِ وَجَنَّةُ الْكَافِرِ",
            "The world is a prison for the believer and a paradise for the disbeliever.",
            "Dunia ini adalah penjara bagi orang beriman dan syurga bagi orang kafir.",
            "Sahih Muslim (2956)",
            "JAKIM MyHadith"),
        new(
            "يَسِّرُوا وَلَا تُعَسِّرُوا، وَبَشِّرُوا وَلَا تُنَفِّرُوا",
            "Make things easy and do not make them difficult; give glad tidings and do not drive people away.",
            "Permudahkanlah dan jangan menyusahkan, berilah khabar gembira dan jangan menjauhkan orang.",
            "Sahih al-Bukhari (69) & Sahih Muslim (1734)",
            "JAKIM MyHadith"),
        new(
            "الْمُسْلِمُ مَنْ سَلِمَ الْمُسْلِمُونَ مِنْ لِسَانِهِ وَيَدِهِ",
            "A true Muslim is one from whose tongue and hand other Muslims are safe.",
            "Seorang Muslim yang sejati ialah orang yang menyelamatkan kaum Muslimin lain daripada gangguan lidah dan tangannya.",
            "Sahih al-Bukhari (10) & Sahih Muslim (40)",
            "JAKIM MyHadith"),
        new(
            "نِعْمَتَانِ مَغْبُونٌ فِيهِمَا كَثِيرٌ مِنَ النَّاسِ: الصِّحَّةُ وَالْفَرَاغُ",
            "There are two blessings which many people lose out on: good health and free time.",
            "Dua nikmat yang sering dilalaikan oleh kebanyakan manusia: kesihatan dan masa lapang.",
            "Sahih al-Bukhari (6412)",
            "JAKIM MyHadith"),
        new(
            "كَلِمَتَانِ خَفِيفَتَانِ عَلَى اللِّسَانِ، ثَقِيلَتَانِ فِي الْمِيزَانِ: سُبْحَانَ اللَّهِ وَبِحَمْدِهِ، سُبْحَانَ اللَّهِ الْعَظِيمِ",
            "Two words are light on the tongue, heavy on the scale, and beloved to the Most Merciful: SubhanAllahi wa bihamdihi, SubhanAllahil-Azim.",
            "Dua kalimah yang ringan di lidah, berat di timbangan, dan disukai Yang Maha Pengasih: Subhanallahi wa bihamdih, Subhanallahil 'Azim.",
            "Sahih al-Bukhari (6406) & Sahih Muslim (2694)",
            "JAKIM MyHadith"),
        new(
            "لَا يَشْكُرُ اللَّهَ مَنْ لَا يَشْكُرُ النَّاسَ",
            "Whoever does not thank people has not thanked Allah.",
            "Tidak bersyukur kepada Allah orang yang tidak berterima kasih kepada manusia.",
            "Sunan Abi Dawud (4811) & Jami' at-Tirmidhi (1954)",
            "JAKIM MyHadith"),
        new(
            "ارْحَمُوا مَنْ فِي الأَرْضِ يَرْحَمْكُمْ مَنْ فِي السَّمَاءِ",
            "Show mercy to those on earth, and the One in the heavens will have mercy upon you.",
            "Kasihanilah sesiapa yang berada di bumi, nescaya yang berada di langit akan mengasihani kamu.",
            "Sunan Abi Dawud (4941) & Jami' at-Tirmidhi (1924)",
            "JAKIM MyHadith"),
        new(
            "الْقَوِيُّ خَيْرٌ وَأَحَبُّ إِلَى اللَّهِ مِنَ الْمُؤْمِنِ الضَّعِيفِ، وَفِي كُلٍّ خَيْرٌ",
            "The strong believer is better and more beloved to Allah than the weak believer, while there is good in both.",
            "Mukmin yang kuat lebih baik dan lebih dicintai Allah daripada mukmin yang lemah, namun pada kedua-duanya ada kebaikan.",
            "Sahih Muslim (2664)",
            "JAKIM MyHadith"),
        new(
            "مَنْ لَمْ يَدَعْ قَوْلَ الزُّورِ وَالْعَمَلَ بِهِ فَلَيْسَ لِلَّهِ حَاجَةٌ فِي أَنْ يَدَعَ طَعَامَهُ وَشَرَابَهُ",
            "Whoever does not give up false speech and acting upon it, Allah has no need of him giving up his food and drink.",
            "Barangsiapa yang tidak meninggalkan perkataan dusta dan perbuatan buruk, maka Allah tidak berhajat pada perbuatannya meninggalkan makan dan minum.",
            "Sahih al-Bukhari (1903)",
            "JAKIM MyHadith"),
        new(
            "انْظُرُوا إِلَى مَنْ هُوَ أَسْفَلَ مِنْكُمْ وَلَا تَنْظُرُوا إِلَى مَنْ هُوَ فَوْقَكُمْ",
            "Look at those who are below you and do not look at those who are above you, so that you do not belittle the blessings of Allah upon you.",
            "Lihatlah kepada orang yang lebih rendah daripada kamu dan janganlah melihat orang yang lebih tinggi daripadamu, supaya kamu tidak meremehkan nikmat Allah ke atasmu.",
            "Sahih Muslim (2963)",
            "JAKIM MyHadith"),
        new(
            "الدَّالُّ عَلَى الْخَيْرِ كَفَاعِلِهِ",
            "Whoever guides someone to goodness will have a reward like the one who did it.",
            "Orang yang menunjukkan jalan kebaikan mendapat pahala seperti orang yang melakukannya.",
            "Sahih Muslim (1893)",
            "JAKIM MyHadith"),
        new(
            "مَا نَقَصَتْ صَدَقَةٌ مِنْ مَالٍ",
            "Charity does not decrease wealth.",
            "Harta tidak akan berkurangan disebabkan oleh sedekah.",
            "Sahih Muslim (2588)",
            "JAKIM MyHadith"),
    ];

    public async Task<HadithResponse> GetAsync(string? lang, int offset, CancellationToken ct)
    {
        var cleanLang = string.Equals(lang?.Trim(), "ms", StringComparison.OrdinalIgnoreCase) ? "ms" : "en";
        var items = new List<HadithItem>(BuiltIn);

        // When Bahasa Melayu is selected, also include live Irsyad al-Hadith reminders from Pejabat Mufti Wilayah Persekutuan!
        if (cleanLang == "ms")
        {
            var live = await GetLiveMuftiWpAsync(ct);
            if (live.Count > 0)
            {
                items = [.. live, .. BuiltIn];
            }
        }

        var dayIndex = (int)(Now().Date - new DateTime(2025, 1, 1)).TotalDays;
        var idx = (((dayIndex + offset) % items.Count) + items.Count) % items.Count;
        var item = items[idx];

        return new HadithResponse(
            item.Arabic,
            cleanLang == "ms" ? item.TextMs : item.TextEn,
            item.Reference,
            item.Source,
            item.Title,
            item.Link,
            idx,
            items.Count,
            cleanLang);
    }

    private async Task<List<HadithItem>> GetLiveMuftiWpAsync(CancellationToken ct)
    {
        var nowMs = Now().ToUnixTimeMilliseconds();
        lock (_gate)
        {
            if (_liveItems is not null && nowMs - _liveFetchedMs < CacheTtl.TotalMilliseconds)
                return _liveItems;
        }

        string? xml = null;
        try
        {
            if (TestFetchAsync is { } hook)
            {
                xml = await hook(MuftiWpFeedUrl, ct);
            }
            else
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, MuftiWpFeedUrl);
                req.Headers.UserAgent.ParseAdd("PhoneBox/1.0");
                using var res = await _http.SendAsync(req, ct);
                if (res.IsSuccessStatusCode)
                    xml = await res.Content.ReadAsStringAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "Could not fetch Mufti WP Irsyad al-Hadith RSS feed");
        }

        var parsed = xml is not null ? ParseMuftiWpRss(xml) : [];
        lock (_gate)
        {
            if (parsed.Count > 0 || _liveItems is null)
                _liveItems = parsed;
            _liveFetchedMs = nowMs;
            return _liveItems;
        }
    }

    internal static List<HadithItem> ParseMuftiWpRss(string xml)
    {
        var list = new List<HadithItem>();
        try
        {
            var doc = XDocument.Parse(xml);
            foreach (var item in doc.Descendants("item").Take(10))
            {
                var title = CleanText(item.Element("title")?.Value);
                var desc = CleanText(item.Element("description")?.Value);
                var link = item.Element("link")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(desc)) continue;
                var summary = string.IsNullOrWhiteSpace(desc) ? title : desc;
                if (summary.Length > 260) summary = summary[..257].TrimEnd() + "…";
                list.Add(new HadithItem(
                    Arabic: "",
                    TextEn: summary,
                    TextMs: summary,
                    Reference: string.IsNullOrWhiteSpace(title) ? "Irsyad al-Hadith" : title,
                    Source: "Pejabat Mufti Wilayah Persekutuan",
                    Title: title,
                    Link: link));
            }
        }
        catch { }
        return list;
    }

    private static string CleanText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var stripped = HtmlTags().Replace(html, " ");
        var decoded = WebUtility.HtmlDecode(stripped);
        return MultiSpace().Replace(decoded, " ").Trim();
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpace();
}
