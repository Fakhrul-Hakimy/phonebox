using Microsoft.AspNetCore.Http;
using PhoneBox.Agent;
using Xunit;

public class HadithTests
{
    [Fact]
    public void BuiltInCollectionHasCompleteAuthenticEntries()
    {
        Assert.True(HadithService.BuiltIn.Count >= 20);
        foreach (var item in HadithService.BuiltIn)
        {
            Assert.False(string.IsNullOrWhiteSpace(item.Arabic));
            Assert.False(string.IsNullOrWhiteSpace(item.TextEn));
            Assert.False(string.IsNullOrWhiteSpace(item.TextMs));
            Assert.False(string.IsNullOrWhiteSpace(item.Reference));
            Assert.Equal("JAKIM MyHadith", item.Source);
        }
    }

    [Fact]
    public async Task ReturnsDailyHadithInEnglishAndMalayAndCyclesWithOffset()
    {
        var svc = new HadithService
        {
            Now = () => new DateTimeOffset(2026, 5, 10, 9, 0, 0, TimeSpan.FromHours(8)),
            TestFetchAsync = (_, _) => Task.FromResult<string?>(null),
        };

        var en0 = await svc.GetAsync("en", 0, CancellationToken.None);
        var en1 = await svc.GetAsync("en", 1, CancellationToken.None);
        var ms0 = await svc.GetAsync("ms", 0, CancellationToken.None);

        Assert.Equal("en", en0.Lang);
        Assert.Equal("ms", ms0.Lang);
        Assert.Equal("JAKIM MyHadith", en0.Source);
        Assert.Equal(en0.Arabic, ms0.Arabic);
        Assert.NotEqual(en0.Text, ms0.Text);
        Assert.NotEqual(en0.Text, en1.Text);
        Assert.Equal(HadithService.BuiltIn.Count, en0.Total);
    }

    [Fact]
    public async Task IncludesLiveMuftiWpIrsyadRssItemsForMalayAndFallsBackGracefully()
    {
        const string sampleRss = """
            <?xml version="1.0" encoding="utf-8"?>
            <rss version="2.0">
              <channel>
                <title>Irsyad al-Hadith</title>
                <item>
                  <title>Irsyad al-Hadith Siri ke-590: Kelebihan Memberi Salam</title>
                  <description>&lt;p&gt;Menyebarkan salam merupakan &lt;strong&gt;amalan mulia&lt;/strong&gt; yang mengeratkan ukhuwah &amp;amp; kasih sayang.&lt;/p&gt;</description>
                  <link>https://muftiwp.gov.my/ms/artikel/irsyad-al-hadith/example</link>
                </item>
              </channel>
            </rss>
            """;

        var parsed = HadithService.ParseMuftiWpRss(sampleRss);
        Assert.Single(parsed);
        Assert.Equal("Pejabat Mufti Wilayah Persekutuan", parsed[0].Source);
        Assert.Equal("Menyebarkan salam merupakan amalan mulia yang mengeratkan ukhuwah & kasih sayang.", parsed[0].TextMs);

        var svc = new HadithService
        {
            Now = () => new DateTimeOffset(2025, 1, 1, 8, 0, 0, TimeSpan.FromHours(8)),
            TestFetchAsync = (_, _) => Task.FromResult<string?>(sampleRss),
        };

        var res = await svc.GetAsync("ms", 0, CancellationToken.None);
        Assert.Equal("Pejabat Mufti Wilayah Persekutuan", res.Source);
        Assert.Contains("amalan mulia", res.Text);
        Assert.Equal(HadithService.BuiltIn.Count + 1, res.Total);

        // Next offset falls through cleanly to built-in JAKIM MyHadith collection
        var next = await svc.GetAsync("ms", 1, CancellationToken.None);
        Assert.Equal("JAKIM MyHadith", next.Source);

        // Network failure falls back gracefully to JAKIM MyHadith without throwing
        var offlineSvc = new HadithService
        {
            Now = () => new DateTimeOffset(2025, 1, 1, 8, 0, 0, TimeSpan.FromHours(8)),
            TestFetchAsync = (_, _) => throw new HttpRequestException("offline"),
        };
        var offline = await offlineSvc.GetAsync("ms", 0, CancellationToken.None);
        Assert.Equal("JAKIM MyHadith", offline.Source);
        Assert.False(string.IsNullOrWhiteSpace(offline.Text));
    }

    [Fact]
    public void LanAllowsHadithEndpoint()
    {
        Assert.True(Lan.AllowedOverLan(new PathString("/api/hadith")));
    }
}
