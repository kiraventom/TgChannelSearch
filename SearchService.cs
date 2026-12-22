using Microsoft.EntityFrameworkCore;
using TgChannelLib;
using TgChannelLib.Model;

namespace TgChannelSearch;

public class SearchService(IChannelInfo channelInfo, ChannelContext context)
{
    public const int MinPromptLength = RecognitionFts.MinPromptLength;

    public async Task<SearchResult> GetResult(ISearchQuery query, SearchItem item = SearchItem.Post)
    {
        ArgumentNullException.ThrowIfNull(query);

        // FTS5 trigram cannot search strings shorter than MinPromptLength characters (and there is
        // nothing to search for); BuildMatchQuery also normalizes the raw prompt (trim + lowercase)
        // and quotes it as an FTS5 phrase, so any user input is safe.
        var match = RecognitionFts.BuildMatchQuery(query.Prompt);
        if (match is null)
            return SearchResult.PromptTooShort;

        var (includePosts, includeComments) = item switch
        {
            SearchItem.Post => (1, 0),
            SearchItem.Comment => (0, 1),
            SearchItem.All => (1, 1),
            _ => throw new NotSupportedException($"Unexpected {nameof(SearchItem)}: {item.ToString()}")
        };

        // One query for both the page (always a single item: LIMIT 1) and the total count
        // (COUNT(*) OVER () over the grouped result). All values are parameters, no concatenation.
        var rows = await context.Database
            .SqlQuery<SearchRow>($"""
                SELECT i."ItemId" AS "ItemId",
                       MAX(CAST(r."Confidence" * 100 AS INTEGER)) AS "Confidence",
                       i."Discriminator" AS "Discriminator",
                       COUNT(*) OVER () AS "TotalCount"
                FROM "RecognitionsFts"
                JOIN "Recognitions" r ON r."RecognitionId" = "RecognitionsFts".rowid
                JOIN "Media" m ON m."MediaId" = r."MediaId"
                JOIN "Item" i ON i."ItemId" = m."ItemId"
                WHERE "RecognitionsFts" MATCH {match}
                  AND (({includePosts} = 1 AND i."Discriminator" = 'Post')
                    OR ({includeComments} = 1 AND i."Discriminator" = 'Comment'))
                GROUP BY i."ItemId"
                ORDER BY MAX(CAST(r."Confidence" * 100 AS INTEGER)) DESC, i."DT" DESC
                LIMIT 1 OFFSET {query.Offset}
                """)
            .ToListAsync();

        var row = rows.FirstOrDefault();
        if (row is null)
            return SearchResult.NothingFound;

        Item found = row.Discriminator switch
        {
            nameof(Post) => await context.Posts.AsNoTracking().FirstOrDefaultAsync(p => p.ItemId == row.ItemId),
            nameof(Comment) => await context.Comments.AsNoTracking().FirstOrDefaultAsync(c => c.ItemId == row.ItemId),
            _ => null,
        };

        if (found is null)
            return SearchResult.NothingFound;

        return new SearchResult(found.BuildLink(channelInfo), row.Confidence, found.DT, row.TotalCount);
    }

    public sealed class SearchRow
    {
        public int ItemId { get; set; }
        public int Confidence { get; set; }
        public string Discriminator { get; set; }
        public int TotalCount { get; set; }
    }
}
