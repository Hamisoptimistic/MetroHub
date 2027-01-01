using System;
using System.Collections.Generic;
using MetroHub.Core.Media;
using Xunit;

namespace MetroHub.Tests;

public sealed class BilibiliSearchClientTests
{
    [Fact]
    public void BuildWbiMixinKeyAndSignedQuery_StripForbiddenCharsAndMatchHash()
    {
        string mixinKey = BilibiliSearchClient.BuildWbiMixinKey(
            "7cd084941338484aae1ad9425b84077c",
            "4932caff0ff746eab6f01bf08b70ac45");
        Assert.Equal("ea1db124af3c7062474693fa704f4ff8", mixinKey);

        string signed = BilibiliSearchClient.BuildWbiSignedQuery("tokyo!'()* rain", page: 1, pageSize: 0, mixinKey, 1700000000);

        Assert.Equal("keyword=tokyo%20rain&order=click&page=1&search_type=video&wts=1700000000&w_rid=3408e1405b8c6bb0d2d59b4c7ddd94cf", signed);
    }

    [Fact]
    public void ParseVideoSearchJson_StripsHtmlNormalizesFieldsDedupesAndChecksCode()
    {
        const string json = """
            {
              "code": 0,
              "data": {
                "result": [
                  {
                    "bvid": "BV1ER4y1Z7nx",
                    "title": "<em class=\"keyword\">Tokyo</em> &amp; Rain",
                    "author": "TestAuthor",
                    "duration": "3:9",
                    "play": 429462,
                    "pubdate": 1669455056,
                    "pic": "//i1.hdslb.com/bfs/archive/abc.jpg"
                  },
                  { "bvid": "BV1ER4y1Z7nx", "title": "Duplicate" },
                  { "bvid": "bad/id", "title": "Invalid Id" }
                ]
              }
            }
            """;

        List<OnlineVideoSearchResult> results = BilibiliSearchClient.ParseVideoSearchJson(json, out int okCode);
        Assert.Equal(0, okCode);
        OnlineVideoSearchResult item = Assert.Single(results);
        Assert.Equal("https://www.bilibili.com/video/BV1ER4y1Z7nx", item.Url);
        Assert.Equal("Tokyo & Rain", item.Title);
        Assert.Equal("TestAuthor", item.Channel);
        Assert.Equal("3:09", item.Duration);
        Assert.Equal("429.5K views", item.ViewCount);
        Assert.NotNull(item.UploadedAgo);
        Assert.Equal("https://i1.hdslb.com/bfs/archive/abc.jpg", item.ThumbnailUrl);
        Assert.False(item.IsAudioOnly);
        Assert.False(item.IsLive);

        Assert.Empty(BilibiliSearchClient.ParseVideoSearchJson("""{"code":-352,"data":{"result":[{"bvid":"BV1","title":"X"}]}}""", out int riskCode));
        Assert.Equal(-352, riskCode);
        Assert.Empty(BilibiliSearchClient.ParseVideoSearchJson("""{"code":0,"data":{"v_voucher":"voucher_abc"}}""", out int voucherCode));
        Assert.Equal(-352, voucherCode);
        Assert.Empty(BilibiliSearchClient.ParseVideoSearchJson("not json", out _));
    }

    [Fact]
    public void ParseSuggestionsJson_CleansDedupesCapsAndRejectsInvalid()
    {
        const string json = """
            {
              "result": {
                "tag": [
                  { "value": "tokyo rain" },
                  { "value": "  TOKYO RAIN " },
                  { "value": "tokyo lofi" },
                  { "value": "tokyo walk" },
                  { "value": "tokyo night" },
                  { "value": "tokyo cafe" },
                  { "value": "tokyo jazz" },
                  { "value": "extra" }
                ]
              }
            }
            """;

        IReadOnlyList<string> results = BilibiliSearchClient.ParseSuggestionsJson(json, maxResults: 6);
        Assert.Equal(["tokyo rain", "tokyo lofi", "tokyo walk", "tokyo night", "tokyo cafe", "tokyo jazz"], results);
        Assert.Empty(BilibiliSearchClient.ParseSuggestionsJson("{}", maxResults: 6));
    }
}
