namespace Relisten.Accounts.Contracts.Library;

public static class FavoriteCatalogTypes
{
    public const string Artist = "artist";
    public const string Collection = "collection";
    public const string Show = "show";
    public const string Source = "source";
    public const string Track = "track";
    public const string ImportedSong = "imported_song";
    public const string ImportedVenue = "imported_venue";
    public const string Playlist = "playlist";
    public const string Song = "song";
    public const string Tour = "tour";
    public const string Venue = "venue";
}

public static class FavoriteDesiredStates
{
    public const string Favorite = "favorite";
    public const string NotFavorite = "not_favorite";

    public static bool IsSupported(string? value) => value is Favorite or NotFavorite;
}

public static class FavoriteChangeTypes
{
    public const string Added = "favorite_added";
    public const string Removed = "favorite_removed";
}
