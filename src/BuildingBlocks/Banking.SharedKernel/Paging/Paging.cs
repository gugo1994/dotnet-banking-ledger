using System.Buffers.Text;
using System.Text;

namespace Banking.SharedKernel;

/// <summary>
/// A request for one page of a keyset-paginated list.
/// </summary>
/// <remarks>
/// <para>WHY KEYSET AND NOT OFFSET. <c>OFFSET 100000 LIMIT 50</c> forces PostgreSQL to read and
/// discard 100 000 rows; page 2000 of a transaction history is a table scan. Keyset ("seek")
/// pagination instead says <c>WHERE (created_at, id) &lt; (@lastCreatedAt, @lastId)</c>, which is an
/// index range scan with constant cost no matter how deep you are. It also cannot skip or repeat
/// rows when new transactions arrive between pages - a real correctness issue for statements.</para>
/// <para>The trade-off: no "jump to page 37". Banking statements are browsed sequentially, so
/// that is an acceptable loss. See docs/04-database-design.md.</para>
/// </remarks>
public sealed record PageRequest
{
    public const int DefaultPageSize = 25;
    public const int MaxPageSize = 200;

    private PageRequest(int pageSize, PageCursor? cursor)
    {
        PageSize = pageSize;
        Cursor = cursor;
    }

    public int PageSize { get; }

    /// <summary>Position to continue from; null means "first page".</summary>
    public PageCursor? Cursor { get; }

    /// <summary>Clamps the page size and decodes the opaque cursor.</summary>
    public static PageRequest Create(int? pageSize, string? cursor)
    {
        var size = pageSize is null or <= 0 ? DefaultPageSize : Math.Min(pageSize.Value, MaxPageSize);
        return new PageRequest(size, PageCursor.Decode(cursor));
    }
}

/// <summary>
/// The opaque continuation token. Base64Url of "{ticks}:{guid}" - the exact tuple used in the
/// WHERE clause, so it always matches a composite index.
/// </summary>
/// <remarks>
/// <c>readonly record struct</c>: two small immutable fields compared by value.
/// The token is opaque *by contract*, not by encryption: clients must not parse it, because the
/// server is free to change the sort key later.
/// </remarks>
public readonly record struct PageCursor(DateTime CreatedAtUtc, Guid Id)
{
    public string Encode()
    {
        var raw = $"{CreatedAtUtc.Ticks}:{Id:N}";
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(raw));
    }

    public static PageCursor? Decode(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            var raw = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token));
            var separator = raw.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0
                || !long.TryParse(raw[..separator], out var ticks)
                || !Guid.TryParseExact(raw[(separator + 1)..], "N", out var id))
            {
                throw new InvalidCursorException();
            }

            return new PageCursor(new DateTime(ticks, DateTimeKind.Utc), id);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            throw new InvalidCursorException();
        }
    }
}

public sealed class InvalidCursorException()
    : InputValidationException("invalid_cursor", "The supplied pagination cursor is not valid.");

/// <summary>One page of results plus the token for the next one.</summary>
/// <remarks>
/// A <c>record</c> because it is an immutable data carrier with value semantics - exactly what
/// records were added to C# for. Generic so every list endpoint returns the same envelope shape.
/// </remarks>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor)
{
    public bool HasMore => NextCursor is not null;
}

/// <summary>Non-generic factory helpers for <see cref="Page{T}"/>.</summary>
/// <remarks>
/// Split out because analyzer rule CA1000 (and plain readability) discourages static members on
/// generic types: <c>Page.Empty&lt;T&gt;()</c> reads better than <c>Page&lt;T&gt;.Empty()</c>.
/// </remarks>
public static class Page
{
    public static Page<T> Empty<T>() => new([], null);

    public static Page<T> Of<T>(IReadOnlyList<T> items, string? nextCursor) => new(items, nextCursor);
}
