using Re.Module.Library.Runtime;
using Re.Platform.Local;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: OverlayWriter <database> <entry-id> [favorite]");
    return 2;
}

var favorite = args.Length > 2
    && bool.TryParse(args[2], out var parsed)
    && parsed;
var repository = new LibraryOverlayRepository(new SqliteAppStore(args[0]));
await repository.UpdateAsync(
    args[1],
    current => (current ?? new LibraryOverlayEntry(args[1])) with
    {
        Favorite = favorite,
        Notes = "from-child-process",
    });
Console.WriteLine(await repository.GetVersionAsync());
return 0;
