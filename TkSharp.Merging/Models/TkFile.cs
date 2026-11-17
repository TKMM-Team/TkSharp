using TkSharp.Core;

namespace TkSharp.Merging.Models;

public struct TkFile
{
    public string FilePath { get; init; }
    
    public ITkSystemSource Source { get; init; }
}