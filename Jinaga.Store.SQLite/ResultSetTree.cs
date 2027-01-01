using System.Collections.Immutable;

namespace Jinaga.Store.SQLite
{
    internal class ResultSetFact
    {
        public string Hash { get; set; } = null!;
        public int FactId { get; set; }
        public string Data { get;set; } = null!;
        public string Type { get; set; } = null!;
        public string Name { get; set; } = null!;
    }

    internal class ResultSetTree
    {
        public ResultSetTree()
        {
            ChildResultSets =  ImmutableDictionary<string, ResultSetTree>.Empty;            
        }

        public ImmutableList<ImmutableDictionary<int, ResultSetFact>> ResultSet { get; set; } = ImmutableList<ImmutableDictionary<int, ResultSetFact>>.Empty;
        public ImmutableDictionary<string, ResultSetTree> ChildResultSets { get; set; } = ImmutableDictionary<string, ResultSetTree>.Empty;

        public int Count
        {
            get
            {
                var count = ResultSet.Count;
                foreach (var child in ChildResultSets.Values)
                {
                    count += child.Count;
                }
                return count;
            }
        }
    }
}