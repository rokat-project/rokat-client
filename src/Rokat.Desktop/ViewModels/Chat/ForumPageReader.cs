namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Reloads a requested number of pages from the current head using fresh cursors.</summary>
internal static class ForumPageReader
{
    public static async Task<ForumPageResult?> ReadAsync(int pageCount, Func<string?, Task<ForumPostPage>> read,
        Func<bool> isCurrent)
    {
        var page = await read(null);
        if (!isCurrent()) return null;
        var firstPage = page;
        var posts = page.Posts.ToList();
        var pagesRead = 1;
        while (pagesRead < pageCount && page.NextCursor is { } cursor)
        {
            page = await read(cursor);
            if (!isCurrent()) return null;
            posts.AddRange(page.Posts);
            pagesRead++;
        }

        return new ForumPageResult(firstPage, posts, page.NextCursor, pagesRead);
    }
}

internal sealed record ForumPageResult(ForumPostPage FirstPage,
    IReadOnlyList<ForumPostDto> Posts, string? NextCursor, int PagesRead);
