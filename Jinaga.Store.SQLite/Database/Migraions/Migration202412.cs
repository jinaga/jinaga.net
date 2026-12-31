using System.Collections.Generic;
using System.Linq;
using Jinaga.Facts;
using Jinaga.Services;

namespace Jinaga.Store.SQLite.Database.Migrations
{
    internal static class Migration202412
    {
        public static void CreateDb(Conn conn)
        {
            //TODO: Add constraints

            string table;

            //Fact Type
            table = @"CREATE TABLE IF NOT EXISTS main.fact_type (
                                fact_type_id INTEGER NOT NULL PRIMARY KEY,
                                name TEXT NOT NULL                      
                            )";
            string ux_fact_type = @"CREATE UNIQUE INDEX IF NOT EXISTS ux_fact_type ON fact_type (name)";
            conn.ExecuteNonQuery(table);
            conn.ExecuteNonQuery(ux_fact_type);


            //Role
            table = @"CREATE TABLE IF NOT EXISTS main.role (
                                role_id INTEGER NOT NULL PRIMARY KEY,
                                defining_fact_type_id INTEGER NOT NULL,
                                name TEXT NOT NULL
                            )";
            string ux_role = @"CREATE UNIQUE INDEX IF NOT EXISTS ux_role ON role (defining_fact_type_id, name)";
            conn.ExecuteNonQuery(table);
            conn.ExecuteNonQuery(ux_role);


            //Fact
            table = @"CREATE TABLE IF NOT EXISTS main.fact (
                                fact_id INTEGER NOT NULL PRIMARY KEY,
                                fact_type_id INTEGER NOT NULL,
                                hash TEXT,
                                data TEXT,
                                date_learned TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                                queued INTEGER NOT NULL DEFAULT 1 CHECK(queued IN (0, 1))
                            )";
            string ux_fact = @"CREATE UNIQUE INDEX IF NOT EXISTS ux_fact ON fact (hash, fact_type_id)";
            conn.ExecuteNonQuery(table);
            conn.ExecuteNonQuery(ux_fact);


            //Edge
            table = @"CREATE TABLE IF NOT EXISTS main.edge (
                                role_id INTEGER NOT NULL,
                                successor_fact_id INTEGER NOT NULL,
                                predecessor_fact_id INTEGER NOT NULL     
                            )";
            string ux_edge = @"CREATE UNIQUE INDEX IF NOT EXISTS ux_edge ON edge (successor_fact_id, predecessor_fact_id, role_id)";
            string ix_successor = @"CREATE INDEX IF NOT EXISTS ix_successor ON edge (successor_fact_id, role_id, predecessor_fact_id)";
            string ix_predecessor = @"CREATE INDEX IF NOT EXISTS ix_predecessor ON edge (predecessor_fact_id, role_id, successor_fact_id)";
            conn.ExecuteNonQuery(table);
            conn.ExecuteNonQuery(ux_edge);
            conn.ExecuteNonQuery(ix_successor);
            conn.ExecuteNonQuery(ix_predecessor);


            //Ancestor
            table = @"CREATE TABLE IF NOT EXISTS main.ancestor (
                                fact_id INTEGER NOT NULL,
                                ancestor_fact_id INTEGER NOT NULL                        
                            )";
            string ux_ancestor = @"CREATE UNIQUE INDEX IF NOT EXISTS ux_ancestor ON ancestor (fact_id, ancestor_fact_id)";
            conn.ExecuteNonQuery(table);
            conn.ExecuteNonQuery(ux_ancestor);


            //PublicKey
            table = @"CREATE TABLE IF NOT EXISTS main.public_key (
                                public_key_id INTEGER NOT NULL PRIMARY KEY,
                                public_key TEXT NOT NULL     
                            )";
            string ux_public_key = @"CREATE UNIQUE INDEX IF NOT EXISTS ux_public_key ON public_key (public_key)";
            conn.ExecuteNonQuery(table);
            conn.ExecuteNonQuery(ux_public_key);


            //Signature
            // An earlier version of the schema did not have the signature column.
            // If the signature column does not exist, drop the table and recreate it.
            var sql = @"SELECT name FROM sqlite_master WHERE type='table' AND name='signature';";
            var tableExists = conn.ExecuteQueryRaw(sql).Any();

            if (tableExists)
            {
                sql = @"PRAGMA table_info(signature)";
                var signatureColumns = conn.ExecuteQueryRaw(sql);
                if (!signatureColumns.Any(column => column["name"] == "signature"))
                {
                    sql = @"DROP TABLE signature";
                    conn.ExecuteNonQuery(sql);
                }
            }

            table = @"CREATE TABLE IF NOT EXISTS main.signature (
                                fact_id INTEGER NOT NULL,
                                public_key_id INTEGER NOT NULL,
                                signature TEXT NOT NULL,
                                date_learned TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP     
                            )";
            string ux_signature = @"CREATE UNIQUE INDEX IF NOT EXISTS ux_signature ON signature (fact_id, public_key_id)";
            conn.ExecuteNonQuery(table);
            conn.ExecuteNonQuery(ux_signature);


            //User
            table = @"CREATE TABLE IF NOT EXISTS main.user (
                                provider TEXT,
                                user_identifier TEXT,
                                private_key TEXT,
                                public_key TEXT
                            )";
            string ux_user = @"CREATE UNIQUE INDEX IF NOT EXISTS ux_user ON user (user_identifier, provider)";
            string ux_user_public_key = @"CREATE UNIQUE INDEX IF NOT EXISTS ux_user_public_key ON user (public_key)";
            conn.ExecuteNonQuery(table);
            conn.ExecuteNonQuery(ux_user);
            conn.ExecuteNonQuery(ux_user_public_key);


            //Bookmark
            table = @"CREATE TABLE IF NOT EXISTS main.bookmark (
                                feed_hash TEXT NOT NULL PRIMARY KEY,
                                bookmark TEXT                           
                            )";
            conn.ExecuteNonQuery(table);


            //MruDate
            table = @"CREATE TABLE IF NOT EXISTS main.mru (
                                specification_hash TEXT NOT NULL PRIMARY KEY,
                                mru_date TEXT NOT NULL              
                            )";
            conn.ExecuteNonQuery(table);

            //OutboundQueue
            table = @"CREATE TABLE IF NOT EXISTS main.outbound_queue (
                            queue_id INTEGER NOT NULL PRIMARY KEY,
                            fact_id INTEGER NOT NULL,
                            graph_data TEXT NOT NULL
                        )";
            conn.ExecuteNonQuery(table);

            // Check if the queued column exists in the fact table.
            sql = @"PRAGMA table_info(fact)";
            var columns = conn.ExecuteQueryRaw(sql);
            bool queuedColumnExists = columns.Any(column => column["name"] == "queued");

            // Check if the queue_bookmark table exists.
            sql = @"SELECT name FROM sqlite_master WHERE type='table' AND name='queue_bookmark'";
            var queueBookmarkExists = conn.ExecuteQueryRaw(sql).Any();

            if (queuedColumnExists && queueBookmarkExists)
            {
                MigrateQueuedFactsToOutboundQueue(conn);
            }
            if (queuedColumnExists)
            {
                // Remove the queued column from the fact table.
                sql = @"ALTER TABLE fact DROP COLUMN queued";
                conn.ExecuteNonQuery(sql);
            }
            if (queueBookmarkExists)
            {
                // Drop the queue_bookmark table as it is no longer needed.
                sql = @"DROP TABLE IF EXISTS queue_bookmark";
                conn.ExecuteNonQuery(sql);
            }
        }

        private static void MigrateQueuedFactsToOutboundQueue(Conn conn)
        {
            var queuedGraph = LoadFactGraphsFromQueueBookmark(conn);
            if (queuedGraph.Any())
            {
                SaveFactGraphsToOutboundQueue(conn, queuedGraph);
            }
        }

        /// <summary>
        /// One row destined for the outbound queue: the graph of a queued fact
        /// and its ancestors, and the fact ID that identifies the row.
        /// </summary>
        private class QueuedGraph
        {
            public FactGraph Graph { get; }
            public int FactId { get; }

            public QueuedGraph(FactGraph graph, int factId)
            {
                Graph = graph;
                FactId = factId;
            }
        }

        private static List<QueuedGraph> LoadFactGraphsFromQueueBookmark(Conn conn)
        {
            // Load the current bookmark from the bookmark table.
            string sql;
            sql = $@"
                SELECT bookmark
                FROM queue_bookmark
                WHERE replicator = 'primary'
            ";
            string bookmark = conn.ExecuteScalar(sql);

            // Interpret the bookmark as a fact ID.
            if (!int.TryParse(bookmark, out int lastFactId))
                lastFactId = 0;

            // Load the facts from the fact table.
            sql = $@"
                SELECT f.fact_id as bookmark, f.fact_id, f.hash, f.data, t.name, p.public_key, s.signature
                FROM fact f
                JOIN fact_type t
                    ON f.fact_type_id = t.fact_type_id
                LEFT JOIN signature s
                    ON s.fact_id = f.fact_id
                LEFT JOIN public_key p
                    ON p.public_key_id = s.public_key_id
                WHERE f.fact_id > {lastFactId}
                    AND queued = 1

                UNION

                SELECT f1.fact_id as bookmark, f2.fact_id, f2.hash, f2.data, t2.name, p.public_key, s.signature
                FROM fact f1
                JOIN ancestor a 
                    ON a.fact_id = f1.fact_id 
                JOIN fact f2 
                    ON f2.fact_id = a.ancestor_fact_id 
                JOIN fact_type t2 
                    ON t2.fact_type_id = f2.fact_type_id
                LEFT JOIN signature s
                    ON s.fact_id = f2.fact_id
                LEFT JOIN public_key p
                    ON p.public_key_id = s.public_key_id
                WHERE f1.fact_id > {lastFactId}
                    AND f1.queued = 1

                ORDER BY 1, 2
            ";
            var factsFromDb = conn.ExecuteQuery<FactWithBookmarkIdAndSignatureFromDb>(sql);

            // Produce a graph for each bookmark.
            var graphs = new List<QueuedGraph>();
            FactGraphBuilder? graphBuilder = null;
            int lastBookmark = 0;
            foreach (var fact in factsFromDb)
            {
                if (graphBuilder == null || lastBookmark != fact.bookmark)
                {
                    if (graphBuilder != null)
                    {
                        graphs.Add(new QueuedGraph(graphBuilder.Build(), lastBookmark));
                    }
                    graphBuilder = new FactGraphBuilder();
                    lastBookmark = fact.bookmark;
                }
                var envelope = Deserializer.LoadEnvelope(fact);
                graphBuilder.Add(envelope);
            }
            if (graphBuilder != null)
            {
                graphs.Add(new QueuedGraph(graphBuilder.Build(), lastBookmark));
            }
            return graphs;
        }

        private static void SaveFactGraphsToOutboundQueue(Conn conn, List<QueuedGraph> queuedGraph)
        {
            var sql = @"
                INSERT INTO outbound_queue (fact_id, graph_data) 
                VALUES (@0, @1)
            ";
            foreach (var graph in queuedGraph)
            {
                var graphData = graph.Graph.ToJson();
                conn.ExecuteNonQuery(sql, graph.FactId, graphData);
            }
        }
    }
}