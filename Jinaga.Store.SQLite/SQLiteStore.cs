using Jinaga.Facts;
using Jinaga.Products;
using Jinaga.Projections;
using Jinaga.Services;
using Jinaga.Store.SQLite.Builder;
using Jinaga.Store.SQLite.Database;
using Jinaga.Store.SQLite.Description;
using Jinaga.Store.SQLite.Generation;
using Jinaga.Visualizers;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jinaga.Store.SQLite
{
    public class SQLiteStore : IStore
    {

        private ConnectionFactory connFactory;
        private readonly ILogger logger;

        private static void EnsureFolderPathIsNotFile(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return;
            }

            string current = Path.GetFullPath(folderPath);
            while (!string.IsNullOrEmpty(current) && current != Path.GetPathRoot(current))
            {
                if (File.Exists(current))
                {
                    throw new IOException($"Cannot create directory. '{current}' is a file, not a folder.");
                }
                current = Path.GetDirectoryName(current);
            }
        }

        public SQLiteStore(string dbFullPath, ILoggerFactory loggerFactory)
        {
            var folder = Path.GetDirectoryName(dbFullPath);
            EnsureFolderPathIsNotFile(folder);
            Directory.CreateDirectory(folder);

            this.connFactory = new ConnectionFactory(dbFullPath);
            this.logger = loggerFactory.CreateLogger<SQLiteStore>();
        }

        public bool IsPersistent => true;

        Task<ImmutableList<Fact>> IStore.Save(FactGraph graph, bool queue, CancellationToken cancellationToken)
        {
            return Save(graph, queue, null, cancellationToken);
        }

        Task<ImmutableList<Fact>> IStore.Save(FactGraph graph, bool queue, string? savedBy, CancellationToken cancellationToken)
        {
            return Save(graph, queue, savedBy, cancellationToken);
        }

        /// <summary>
        /// Saves the facts in the graph. When the facts are queued, records that
        /// <paramref name="savedBy"/> saved the graph's last fact and every fact
        /// this save adds. A null <paramref name="savedBy"/> records nothing.
        /// </summary>
        private Task<ImmutableList<Fact>> Save(FactGraph graph, bool queue, string? savedBy, CancellationToken cancellationToken)
        {
            if (graph.FactReferences.IsEmpty)
            {
                return Task.FromResult(ImmutableList<Fact>.Empty);
            }
            else
            {
                // One transaction for the whole graph, so a read on another
                // connection sees either none of these facts or all of them.
                // The list of added facts is built inside the transaction and
                // returned from it, because a rolled back attempt is retried
                // and a list appended to outside would carry a fact once per
                // attempt.
                var newFacts = connFactory.WithTxn(
                    (conn, id) =>
                    {
                        var inserted = ImmutableList<Fact>.Empty;
                        foreach (var factReference in graph.FactReferences)
                        {
                            var envelope = graph.GetEnvelope(factReference);
                            if (SaveFact(conn, graph, factReference, envelope, queue, savedBy))
                            {
                                inserted = inserted.Add(envelope.Fact);
                            }
                        }
                        return inserted;
                    },
                    true
                );
                logger.LogInformation("SQLite saved {count} facts", newFacts.Count);
                return Task.FromResult(newFacts);
            }
        }

        /// <summary>
        /// Stores one fact of the graph on the transaction's connection, and
        /// reports whether this call is the one that inserted it. The caller
        /// owns the transaction, so every fact of the graph commits together.
        /// </summary>
        private bool SaveFact(Conn conn, FactGraph graph, FactReference factReference, FactEnvelope envelope, bool queue, string? savedBy)
        {
            string sql;
            bool factInserted = false;

            // Refuse a fact whose predecessors are in neither the graph nor
            // the store. The check shares the transaction with the write, so
            // no other connection can remove a predecessor between them.
            var missingPredecessors = FindMissingPredecessors(conn, envelope.Fact);
            if (!missingPredecessors.IsEmpty)
            {
                throw new InvalidOperationException(
                    $"Cannot save the fact {envelope.Fact.Reference} because it has predecessors that are in neither the graph nor the store: {string.Join(", ", missingPredecessors)}.");
            }

            // Select or insert into FactType table.  Gets a FactTypeId
            sql = @"
                SELECT fact_type_id 
                FROM fact_type 
                WHERE name = @0
            ";
            var factTypeId = conn.ExecuteScalar(sql, envelope.Fact.Reference.Type);
            if (factTypeId == "")
            {
                sql = @"
                    INSERT OR IGNORE INTO fact_type (name) 
                    VALUES (@0)
                ";
                conn.ExecuteNonQuery(sql, envelope.Fact.Reference.Type);
                sql = @"
                    SELECT fact_type_id 
                    FROM fact_type 
                    WHERE name = @0
                ";
                factTypeId = conn.ExecuteScalar(sql, envelope.Fact.Reference.Type);
            }

            // Select or insert into Fact table.  Gets a FactId
            sql = @"
                SELECT fact_id FROM fact 
                WHERE hash = @0 AND fact_type_id = @1
            ";
            var factId = conn.ExecuteScalar(sql, envelope.Fact.Reference.Hash, factTypeId);
            if (factId == "")
            {
                factInserted = true;
                string data = Fact.Canonicalize(envelope.Fact.Fields, envelope.Fact.Predecessors);
                sql = @"
                    INSERT OR IGNORE INTO fact (fact_type_id, hash, data) 
                    VALUES (@0, @1, @2)
                ";
                conn.ExecuteNonQuery(sql, factTypeId, envelope.Fact.Reference.Hash, data);
                sql = @"
                    SELECT fact_id 
                    FROM fact 
                    WHERE hash = @0 AND fact_type_id = @1
                ";
                factId = conn.ExecuteScalar(sql, envelope.Fact.Reference.Hash, factTypeId);

                // Insert into the outbound_queue table
                if (queue)
                {
                    var graphToQueue = graph.GetSubgraph(factReference);
                    string graphData = graphToQueue.ToJson();
                    sql = @"
                        INSERT INTO outbound_queue (fact_id, graph_data) 
                        VALUES (@0, @1)
                    ";
                    conn.ExecuteNonQuery(sql, factId, graphData);
                }

                // For each predecessor of the inserted fact ...
                foreach (var predecessor in envelope.Fact.Predecessors)
                {
                    // Select or insert into Role table.  Gets a RoleId
                    sql = @"
                        SELECT role_id 
                        FROM role 
                        WHERE defining_fact_type_id = @0 AND name = @1
                    ";
                    var roleId = conn.ExecuteScalar(sql, factTypeId, predecessor.Role);
                    if (roleId == "")
                    {
                        sql = @"
                            INSERT OR IGNORE INTO role (defining_fact_type_id, name) 
                            VALUES (@0, @1)
                        ";
                        conn.ExecuteNonQuery(sql, factTypeId, predecessor.Role);
                        sql = @"
                            SELECT role_id 
                            FROM role 
                            WHERE defining_fact_type_id = @0 AND name = @1
                        ";
                        roleId = conn.ExecuteScalar(sql, factTypeId, predecessor.Role);
                    }

                    // Insert into Edge and Ancestor tables
                    string predecessorFactId;
                    switch (predecessor)
                    {
                        case PredecessorSingle s:
                            predecessorFactId = getFactId(conn, s.Reference);
                            InsertEdge(conn, roleId, factId, predecessorFactId);
                            InsertAncestors(conn, factId, predecessorFactId);
                            break;
                        case PredecessorMultiple m:
                            foreach (var predecessorMultipleReference in m.References)
                            {
                                predecessorFactId = getFactId(conn, predecessorMultipleReference);
                                InsertEdge(conn, roleId, factId, predecessorFactId);
                                InsertAncestors(conn, factId, predecessorFactId);
                            }
                            break;
                        default:
                            break;
                    }
                }
            }

            // The user saved the fact they asked for, whether or not the
            // store already had it, and every fact this save added. The
            // record outlives the queue row: the queue reads it, and so can
            // provenance.
            if (queue && savedBy != null &&
                (factInserted || factReference.Equals(graph.Last)))
            {
                var saverPublicKeyId = GetOrInsertPublicKeyId(conn, savedBy);
                sql = @"
                    INSERT OR IGNORE INTO fact_saver (fact_id, public_key_id)
                    VALUES (@0, @1)
                ";
                conn.ExecuteNonQuery(sql, factId, saverPublicKeyId);
            }

            foreach (var signature in envelope.Signatures)
            {
                // Select or insert into the public_key table.  Gets a public_key_id.
                var publicKeyId = GetOrInsertPublicKeyId(conn, signature.PublicKey);

                // Insert into the signature table if it doesn't already exist.
                sql = @"
                    INSERT OR IGNORE INTO signature (fact_id, public_key_id, signature) 
                    VALUES (@0, @1, @2)
                ";
                conn.ExecuteNonQuery(sql, factId, publicKeyId, signature.Signature);
            }
            return factInserted;
        }

        /// <summary>
        /// Returns the predecessors of a fact that are not yet stored, which
        /// is empty when every predecessor resolves. Save stores a graph in
        /// topological order within one transaction, so by the time it
        /// reaches a successor every predecessor that the graph carries is
        /// already stored. One that is still absent is therefore in neither
        /// the graph nor the store.
        /// A predecessor that does not resolve has no fact ID, and the empty
        /// string that the lookup returns would go into
        /// edge.predecessor_fact_id and ancestor.ancestor_fact_id. SQLite's
        /// type affinity stores it as text even though both columns are
        /// declared INTEGER NOT NULL, so the fact would be stored with an
        /// edge to nothing and an ancestor closure that lacks the
        /// predecessor's ancestors, which every later query and purge reads
        /// as true.
        /// A fact that is already stored writes no edges, so its predecessors
        /// are not checked.
        /// </summary>
        private ImmutableList<FactReference> FindMissingPredecessors(Conn conn, Fact fact)
        {
            if (getFactId(conn, fact.Reference) != "")
            {
                return ImmutableList<FactReference>.Empty;
            }

            return fact.GetAllPredecessorReferences()
                .Where(predecessorReference => getFactId(conn, predecessorReference) == "")
                .ToImmutableList();
        }

        /// <summary>
        /// The public_key_id for the given key, inserting the key if the database
        /// does not have it yet. Every reference to a key resolves through this
        /// table, so a key has one spelling in the database.
        /// </summary>
        private string GetOrInsertPublicKeyId(Conn conn, string publicKey)
        {
            string sql = @"
                SELECT public_key_id
                FROM public_key
                WHERE public_key = @0
            ";
            var publicKeyId = conn.ExecuteScalar(sql, publicKey);
            if (publicKeyId == "")
            {
                sql = @"
                    INSERT OR IGNORE INTO public_key (public_key)
                    VALUES (@0)
                ";
                conn.ExecuteNonQuery(sql, publicKey);
                sql = @"
                    SELECT public_key_id
                    FROM public_key
                    WHERE public_key = @0
                ";
                publicKeyId = conn.ExecuteScalar(sql, publicKey);
            }
            return publicKeyId;
        }

        private string getFactId(Conn conn, FactReference factReference)
        {
            string sql;

            sql = @"
                SELECT fact_type_id
                FROM fact_type
                WHERE name = @0
            ";
            var factTypeId = conn.ExecuteScalar(sql, factReference.Type);

            sql = @"
                SELECT fact_id
                FROM fact
                WHERE hash = @0 AND fact_type_id = @1
            ";
            return conn.ExecuteScalar(sql, factReference.Hash, factTypeId);
        }


        private void InsertAncestors(Conn conn, string factId, string predecessorFactId)
        {
            string sql;

            sql = @"
                INSERT OR IGNORE INTO ancestor 
                    (fact_id, ancestor_fact_id)
                SELECT @0, @1
                UNION
                SELECT @0, ancestor_fact_id
                FROM ancestor
                WHERE fact_id = @1
            ";
            conn.ExecuteNonQuery(sql, factId, predecessorFactId);
        }


        private void InsertEdge(Conn conn, string roleId, string successorFactId, string predecessorFactId)
        {
            string sql;

            sql = @"
                INSERT OR IGNORE INTO edge (role_id, successor_fact_id, predecessor_fact_id) 
                VALUES (@0, @1, @2)
            ";
            conn.ExecuteNonQuery(sql, roleId, successorFactId, predecessorFactId);
        }


        Task<FactGraph> IStore.Load(ImmutableList<FactReference> references, CancellationToken cancellationToken)
        {
            if (references.IsEmpty)
            {
                return Task.FromResult(FactGraph.Empty);
            }
            else
            {
                var factsFromDb = connFactory.WithConn(
                    (conn, id) =>
                        {
                            var referenceValues = references.Select((f, i) => $"(@{2*i}, @{2*i+1})").ToArray();

                            var parameters = new List<object>();
                            for (int i = 0; i < references.Count; i++)
                            {
                                parameters.Add(references[i].Hash);
                                parameters.Add(references[i].Type);
                            }

                            string sql = $@"
                                SELECT
                                    f.fact_id,
                                    f.hash, 
                                    f.data,
                                    t.name,
                                    p.public_key,
                                    s.signature
                                FROM fact f 
                                JOIN fact_type t 
                                    ON f.fact_type_id = t.fact_type_id
                                LEFT JOIN signature s
                                    ON s.fact_id = f.fact_id
                                LEFT JOIN public_key p
                                    ON p.public_key_id = s.public_key_id
                                WHERE (f.hash,t.name) 
                                    IN (VALUES {String.Join(",", referenceValues)} )

                            UNION 

                                SELECT
                                    f2.fact_id,
                                    f2.hash, 
                                    f2.data,
                                    t2.name,
                                    p.public_key,
                                    s.signature
                                FROM fact f1 
                                JOIN fact_type t1 
                                    ON 
                                        f1.fact_type_id = t1.fact_type_id
                                            AND
                                        (f1.hash,t1.name) IN (VALUES {String.Join(",", referenceValues)} ) 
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
                            ";

                            return conn.ExecuteQuery<FactWithIdAndSignatureFromDb>(sql, parameters.ToArray());
                        },
                    true   //exponential backoff
                );

                logger.LogTrace("SQLite loaded {count} facts", factsFromDb.Count());

                FactGraphBuilder fb = new FactGraphBuilder() ;
            
                foreach (FactEnvelope envelope in factsFromDb.Deserialize()) 
                {
                    fb.Add(envelope);
                }

                return Task.FromResult(fb.Build());
            }
        }


        Task<ImmutableDictionary<FactReference, DateTime>> IStore.LoadDatesLearned(ImmutableList<FactReference> references, CancellationToken cancellationToken)
        {
            if (references.IsEmpty)
            {
                return Task.FromResult(ImmutableDictionary<FactReference, DateTime>.Empty);
            }

            // SQLite enforces a maximum number of bound parameters per statement, and each
            // reference binds two of them, so batch the query the way ListKnown does.
            const int maxReferencesPerBatch = 400;

            var builder = ImmutableDictionary.CreateBuilder<FactReference, DateTime>();
            foreach (var batch in references
                .Distinct()
                .Select((f, i) => new { f, i })
                .GroupBy(x => x.i / maxReferencesPerBatch)
                .Select(g => g.Select(x => x.f).ToImmutableList()))
            {
                var datesFromDb = connFactory.WithConn(
                    (conn, id) =>
                    {
                        var referenceValues = batch.Select((f, i) => $"(@{2 * i}, @{2 * i + 1})").ToArray();

                        var parameters = new List<object>();
                        foreach (var reference in batch)
                        {
                            parameters.Add(reference.Hash);
                            parameters.Add(reference.Type);
                        }

                        string sql = $@"
                                SELECT
                                    f.hash,
                                    t.name,
                                    f.date_learned
                                FROM fact f
                                JOIN fact_type t
                                    ON f.fact_type_id = t.fact_type_id
                                WHERE (f.hash,t.name)
                                    IN (VALUES {String.Join(",", referenceValues)} )
                            ";

                        return conn.ExecuteQuery<DateLearnedFromDb>(sql, parameters.ToArray());
                    },
                    true   //exponential backoff
                );

                foreach (var row in datesFromDb)
                {
                    if (TryParseDateLearned(row.date_learned, out var dateLearned))
                    {
                        builder[new FactReference(row.name, row.hash)] = dateLearned;
                    }
                }
            }

            return Task.FromResult(builder.ToImmutable());
        }

        /// <summary>
        /// Reads a date_learned column. The column defaults to CURRENT_TIMESTAMP, which SQLite
        /// writes in UTC with one-second resolution, so the result is always UTC.
        /// </summary>
        private static bool TryParseDateLearned(string value, out DateTime dateLearned)
        {
            const DateTimeStyles utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
            if (DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, utc, out var parsed) ||
                DateTime.TryParse(value, CultureInfo.InvariantCulture, utc, out parsed))
            {
                dateLearned = parsed;
                return true;
            }
            dateLearned = default;
            return false;
        }

        public Task<ImmutableList<FactReference>> ListKnown(ImmutableList<FactReference> factReferences)
        {

            if (factReferences.IsEmpty)
            {
                return Task.FromResult(ImmutableList<FactReference>.Empty);
            }
            else
            {
                var knownReferences = connFactory.WithConn(
                    (conn, id) => SelectKnownReferences(conn, factReferences),
                    true   //exponential backoff
                );

                logger.LogTrace("SQLite listed {knownCount} known facts of {givenCount}", knownReferences.Count, factReferences.Count);
                return Task.FromResult(knownReferences);
            }
        }

        /// <summary>
        /// The subset of <paramref name="factReferences"/> that this connection holds,
        /// matched on hash and type together. Takes a connection rather than opening one,
        /// so a caller already inside a transaction gets an answer from that transaction's
        /// snapshot.
        /// </summary>
        private static ImmutableList<FactReference> SelectKnownReferences(Conn conn, ImmutableList<FactReference> factReferences)
        {
            // SQLite enforces a maximum number of bound parameters per statement
            // (SQLITE_MAX_VARIABLE_NUMBER, commonly 999). Each reference binds 2
            // parameters (hash, type), so batch the query to stay comfortably under
            // that limit while keeping the query parameterized.
            const int maxReferencesPerBatch = 400;

            var knownReferences = ImmutableList<FactReference>.Empty;
            foreach (var batch in factReferences
                .Select((f, i) => new { f, i })
                .GroupBy(x => x.i / maxReferencesPerBatch)
                .Select(g => g.Select(x => x.f).ToImmutableList()))
            {
                var referenceValues = batch.Select((f, i) => $"(@{2*i}, @{2*i+1})").ToArray();

                var parameters = new List<object>();
                foreach (var f in batch)
                {
                    parameters.Add(f.Hash);
                    parameters.Add(f.Type);
                }

                string sql;
                sql = $@"
                        SELECT f.hash,
                               t.name
                        FROM fact f
                        JOIN fact_type t
                            ON f.fact_type_id = t.fact_type_id
                        WHERE (f.hash,t.name)
                            IN (VALUES {String.Join(",", referenceValues)} )
                    ";

                var referencesFromDb = conn.ExecuteQuery<ReferenceFromDb>(sql, parameters.ToArray());

                knownReferences = knownReferences.AddRange(referencesFromDb
                    .Select(r => new FactReference(r.name, r.hash)));
            }

            return knownReferences;
        }

        /// <summary>
        /// Whether this connection holds every given of the specification: the reference
        /// <paramref name="givenTuple"/> binds to each given's label is stored, and that
        /// reference's type is the type the label declares.
        /// </summary>
        private static bool AreGivensHeld(Conn conn, FactReferenceTuple givenTuple, Specification specification)
        {
            var references = ImmutableList<FactReference>.Empty;
            foreach (var given in specification.Givens)
            {
                var reference = givenTuple.Get(given.Label.Name);
                if (reference.Type != given.Label.Type)
                {
                    return false;
                }
                references = references.Add(reference);
            }

            if (references.IsEmpty)
            {
                return true;
            }

            var knownReferences = SelectKnownReferences(conn, references).ToImmutableHashSet();
            return references.All(reference => knownReferences.Contains(reference));
        }


        Task<ImmutableList<Product>> IStore.Read(FactReferenceTuple givenTuple, Specification specification, CancellationToken cancellationToken)
        {
            // One deferred transaction for the whole read. SQLite takes the
            // read snapshot at the first statement and holds it until the
            // transaction ends, so the fact type and role lookups, the root
            // query and every child query all see the same committed state.
            // A specification the current schema cannot satisfy returns a
            // null query tree rather than running one, and so does one whose
            // givens this replica does not hold.
            (SqlQueryTree? sqlQueryTree, ResultSetTree? resultSets) = connFactory.WithTxn<(SqlQueryTree?, ResultSetTree?)>(
                    (conn, id) =>
                    {
                        // A replica reads nothing until it holds every given. The check runs
                        // inside this transaction, so it and the query see one snapshot.
                        if (!AreGivensHeld(conn, givenTuple, specification))
                        {
                            return (null, null);
                        }

                        var factTypes = LoadFactTypes(conn);
                        var factTypeMap = factTypes.Select(factType => KeyValuePair.Create(factType.name, factType.fact_type_id)).ToImmutableDictionary();

                        var roles = LoadRoles(conn);
                        var roleMap = roles
                            .GroupBy(
                                role => role.defining_fact_type_id,
                                role => KeyValuePair.Create(role.name, role.role_id)
                            )
                            .Select(
                                pair => KeyValuePair.Create(pair.Key, pair.ToImmutableDictionary())
                            )
                            .ToImmutableDictionary();

                        var descriptionBuilder = new ResultDescriptionBuilder(factTypeMap, roleMap);

                        var description = descriptionBuilder.Build(givenTuple, specification);

                        if (!description.QueryDescription.IsSatisfiable())
                        {
                            return (null, null);
                        }

                        var queryTree = SqlGenerator.CreateSqlQueryTree(description);
                        return (queryTree, ExecuteQueryTree(queryTree, conn));
                    },
                    true   //exponential backoff
            );

            if (sqlQueryTree == null || resultSets == null)
            {
                return Task.FromResult(ImmutableList<Product>.Empty);
            }

            var givenProduct = Product.Empty;
            foreach (var given in specification.Givens)
            {
                var reference = givenTuple.Get(given.Label.Name);
                givenProduct = givenProduct.With(
                    given.Label.Name,
                    new SimpleElement(reference)
                );
            }

            logger.LogInformation("SQLite read {count} facts", resultSets.Count);
            return Task.FromResult(sqlQueryTree.ResultsToProducts(resultSets, givenProduct));
        }

        private ResultSetTree ExecuteQueryTree(SqlQueryTree sqlQueryTree, Conn conn)
        {
            var resultSetTree = ExecuteQuery(sqlQueryTree, conn);

            foreach (var childQuery in sqlQueryTree.ChildQueries)
            {
                var childResultSet = ExecuteQueryTree(childQuery.Value, conn);
                resultSetTree.ChildResultSets = resultSetTree.ChildResultSets.Add(childQuery.Key, childResultSet);
            };

            return resultSetTree;
        }

        private static ResultSetTree ExecuteQuery(SqlQueryTree sqlQueryTree, Conn conn)
        {
            var sqlQuery = sqlQueryTree.SqlQuery;
            if (string.IsNullOrEmpty(sqlQuery.Sql))
            {
                return new ResultSetTree();
            }

            var dataRows = conn.ExecuteQueryRaw(sqlQueryTree.SqlQuery.Sql, sqlQueryTree.SqlQuery.Parameters.ToArray());
            var resultSet = dataRows.Select(dataRow =>
            {
                var resultSetRow = sqlQuery.Labels.Aggregate(ImmutableDictionary<int, ResultSetFact>.Empty,
                                                    (acc, next) =>
                                                    {
                                                        var fact = new ResultSetFact();
                                                        fact.Hash = dataRow[$"hash{next.Index}"];
                                                        fact.FactId = int.Parse(dataRow[$"id{next.Index}"]);
                                                        fact.Data = dataRow[$"data{next.Index}"];
                                                        fact.Type = next.Type;
                                                        fact.Name = next.Name;
                                                        // Keyed by fact rather than by label,
                                                        // because two labels can name one
                                                        // fact. Both read the same row.
                                                        return acc.SetItem(next.Index, fact);
                                                    });

                return resultSetRow;
            });

            var resultSetTree = new ResultSetTree();

            resultSetTree.ResultSet = resultSet.ToImmutableList();
            return resultSetTree;
        }

        private IEnumerable<FactTypeFromDb> LoadFactTypesFromSpecification(Specification specification)
        {
            return connFactory.WithConn(
                    (conn, id) => LoadFactTypes(conn),
                    true   //exponential backoff
                );
        }

        /// <summary>
        /// Reads the fact types on the caller's connection, so a caller that
        /// holds a transaction reads them in the same snapshot as the query
        /// that uses them.
        /// </summary>
        private static IEnumerable<FactTypeFromDb> LoadFactTypes(Conn conn)
        {
            //TODO: Now we load all factTypes from the DB.  Optimize by caching, and by adding only the factTypes used in the specification
            string sql;
            sql = $@"
                SELECT fact_type_id , name 
                FROM fact_type
            ";
            return conn.ExecuteQuery<FactTypeFromDb>(sql);
        }

        private IEnumerable<RoleFromDb> LoadRolesFromSpecification(Specification specification, object factTypes)
        {
            return connFactory.WithConn(
                    (conn, id) => LoadRoles(conn),
                    true   //exponential backoff
                );
        }

        /// <summary>
        /// Reads the roles on the caller's connection, so a caller that holds
        /// a transaction reads them in the same snapshot as the query that
        /// uses them.
        /// </summary>
        private static IEnumerable<RoleFromDb> LoadRoles(Conn conn)
        {
            //TODO: Now we load all roles from the DB.  Optimize by caching, and by adding only the roles used in the specification
            string sql;
            sql = $@"
                SELECT role_id, defining_fact_type_id, name
                FROM role                                             
            ";
            return conn.ExecuteQuery<RoleFromDb>(sql);
        }

        private IEnumerable<FactTypeFromDb> LoadFactTypesFromReferences(ImmutableList<FactReference> references)
        {
            //TODO: Now we load all factTypes from the DB.  Optimize by caching, and by adding only the factTypes appearing in the references
            var factTypeResult = connFactory.WithConn(
                    (conn, id) =>
                    {
                        string sql;
                        sql = $@"
                            SELECT fact_type_id , name 
                            FROM fact_type
                        ";
                        return conn.ExecuteQuery<FactTypeFromDb>(sql);
                    },
                    true   //exponential backoff
                );
            return factTypeResult;
        }

        private class FactTypeFromDb
        {
            public int fact_type_id { get; set; }
            public string name { get; set; } = null!;
        }

        private class RoleFromDb
        {
            public int role_id { get; set; }
            public int defining_fact_type_id { get; set; }
            public string name { get; set; } = null!;
        }


        public Task SaveBookmark(string feed, string bookmark)
        {
            connFactory.WithTxn(
                 (conn, id) =>
                 {
                     {
                        string sql;

                        sql = @"
                            INSERT OR REPLACE INTO bookmark (feed_hash, bookmark)                        
                            VALUES  (@0, @1)
                        ";
                        return conn.ExecuteNonQuery(sql, feed, bookmark);
                     }
                 },
                 true
             );
            return Task.FromResult("");
        }


        public Task<string> LoadBookmark(string feed)
        {
            var bookMark = connFactory.WithTxn(
                (conn, id) =>
                {                   
                    {
                        string sql;
                        sql = @"
                            SELECT bookmark
                            FROM bookmark
                            WHERE feed_hash = @0
                        ";
                        return conn.ExecuteScalar(sql, feed);
                    }                   
                },
                true
            );
            return Task.FromResult(bookMark);
        }


        public Task SetMruDate(string specificationHash, DateTime mruDate)
        {

            //Accepts UTC and local time
            connFactory.WithTxn(
                (conn, id) =>
                {
                    {
                        string sql;

                        sql = @"
                            INSERT OR REPLACE INTO mru (specification_hash, mru_date)                        
                            VALUES  (@0, @1)
                        ";
                        return conn.ExecuteNonQuery(sql, specificationHash, mruDate.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss"));
                    }
                },
                true
            );
            return Task.FromResult("");
        }


        public Task<DateTime?> GetMruDate(string specificationHash)
        {

            //Has to return UTC time !!!

            string mruDateString = connFactory.WithTxn(
               (conn, id) =>
               {
                   {
                        string sql;

                        sql = @"
                            SELECT mru_date
                            FROM mru
                            WHERE specification_hash = @0
                        ";
                        return conn.ExecuteScalar(sql, specificationHash);
                   }
               },
               true
            );
            DateTime mruDate;
            if (DateTime.TryParseExact(mruDateString, "yyyy-MM-dd HH:mm:ss", null, DateTimeStyles.AssumeUniversal, out mruDate))
            {
                return Task.FromResult((DateTime?)mruDate.ToUniversalTime());
            }
            else
            {
                return Task.FromResult((DateTime?)null);
            }
            
        }

        public Task<QueuedFacts> GetQueue()
        {
            // Load the graphs from the outbound_queue table.
            var graphsFromDb = connFactory.WithConn(
                (conn, id) =>
                {
                    string sql;
                    sql = $@"
                        SELECT q.fact_id, q.graph_data
                        FROM outbound_queue q
                        ORDER BY q.queue_id
                    ";
                    return conn.ExecuteQuery<GraphFromDb>(sql);
                },
                true
            );

            // Merge the graphs, and record the bookmark that acknowledges each
            // queued fact. A row's graph ends with the fact that was queued,
            // preceded by its ancestors. The bookmark deletes every row up to
            // a fact ID, so it runs as the highest ID seen so far rather than
            // this row's own ID.
            var mergedGraph = FactGraph.Empty;
            var queuedFacts = ImmutableList.CreateBuilder<QueuedFact>();
            int highestFactId = 0;
            int count = 0;
            foreach (var graphFromDb in graphsFromDb)
            {
                var graph = DeserializeFactGraph(graphFromDb.graph_data);
                mergedGraph = mergedGraph.Merge(graph);
                if (graphFromDb.fact_id > highestFactId)
                {
                    highestFactId = graphFromDb.fact_id;
                }
                if (graph.FactReferences.Count > 0)
                {
                    queuedFacts.Add(new QueuedFact(graph.Last, highestFactId.ToString()));
                }
                count++;
            }

            // Return the graphs and the bookmarks that acknowledge them.
            logger.LogTrace("SQLite read {count} queued graphs", count);
            return Task.FromResult(new QueuedFacts(mergedGraph, queuedFacts.ToImmutable()));
        }

        Task<ImmutableDictionary<FactReference, ImmutableHashSet<string>>> IStore.LoadSavers(ImmutableList<FactReference> references, CancellationToken cancellationToken)
        {
            if (references.IsEmpty)
            {
                return Task.FromResult(ImmutableDictionary<FactReference, ImmutableHashSet<string>>.Empty);
            }

            // Each reference binds two parameters, so batch the query the way
            // LoadDatesLearned does.
            const int maxReferencesPerBatch = 400;

            var builder = ImmutableDictionary.CreateBuilder<FactReference, ImmutableHashSet<string>>();
            foreach (var batch in references
                .Distinct()
                .Select((f, i) => new { f, i })
                .GroupBy(x => x.i / maxReferencesPerBatch)
                .Select(g => g.Select(x => x.f).ToImmutableList()))
            {
                var saversFromDb = connFactory.WithConn(
                    (conn, id) =>
                    {
                        var referenceValues = batch.Select((f, i) => $"(@{2 * i}, @{2 * i + 1})").ToArray();

                        var parameters = new List<object>();
                        foreach (var reference in batch)
                        {
                            parameters.Add(reference.Hash);
                            parameters.Add(reference.Type);
                        }

                        string sql = $@"
                                SELECT
                                    f.hash,
                                    t.name,
                                    pk.public_key
                                FROM fact f
                                JOIN fact_type t
                                    ON f.fact_type_id = t.fact_type_id
                                JOIN fact_saver s
                                    ON s.fact_id = f.fact_id
                                JOIN public_key pk
                                    ON pk.public_key_id = s.public_key_id
                                WHERE (f.hash,t.name)
                                    IN (VALUES {String.Join(",", referenceValues)} )
                            ";

                        return conn.ExecuteQuery<SaverFromDb>(sql, parameters.ToArray());
                    },
                    true   //exponential backoff
                );

                foreach (var row in saversFromDb)
                {
                    var reference = new FactReference(row.name, row.hash);
                    var savers = builder.TryGetValue(reference, out var existing)
                        ? existing
                        : ImmutableHashSet<string>.Empty;
                    builder[reference] = savers.Add(row.public_key);
                }
            }

            return Task.FromResult(builder.ToImmutable());
        }

        private FactGraph DeserializeFactGraph(string json)
        {
            var envelopes = new List<FactEnvelope>();
            using (JsonDocument document = JsonDocument.Parse(json))
            {
                foreach (var element in document.RootElement.EnumerateArray())
                {
                    var type = element.GetProperty("type").GetString()!;
                    var factElement = element.GetProperty("fact");
                    var fields = DeserializeFields(factElement.GetProperty("fields"));
                    var predecessors = DeserializePredecessors(factElement.GetProperty("predecessors"));
                    var fact = Fact.Create(type, fields, predecessors);

                    var signatures = element.GetProperty("signatures")
                        .EnumerateArray()
                        .Select(s => new FactSignature(s.GetProperty("publicKey").GetString()!, s.GetProperty("signature").GetString()!))
                        .ToImmutableList();

                    envelopes.Add(new FactEnvelope(fact, signatures));
                }
            }

            var builder = new FactGraphBuilder();
            foreach (var envelope in envelopes)
            {
                builder.Add(envelope);
            }
            return builder.Build();
        }

        private ImmutableList<Field> DeserializeFields(JsonElement fieldsElement)
        {
            var fields = ImmutableList<Field>.Empty;
            foreach (var field in fieldsElement.EnumerateObject())
            {
                switch (field.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        fields = fields.Add(new Field(field.Name, new FieldValueString(field.Value.GetString()!)));
                        break;
                    case JsonValueKind.Number:
                        fields = fields.Add(new Field(field.Name, new FieldValueNumber(field.Value.GetDouble())));
                        break;
                    case JsonValueKind.True:
                    case JsonValueKind.False:
                        fields = fields.Add(new Field(field.Name, new FieldValueBoolean(field.Value.GetBoolean())));
                        break;
                    case JsonValueKind.Null:
                        fields = fields.Add(new Field(field.Name, FieldValue.Null));
                        break;
                }
            }
            return fields;
        }

        private ImmutableList<Predecessor> DeserializePredecessors(JsonElement predecessorsElement)
        {
            var predecessors = ImmutableList<Predecessor>.Empty;
            foreach (var predecessor in predecessorsElement.EnumerateObject())
            {
                switch (predecessor.Value.ValueKind)
                {
                    case JsonValueKind.Object:
                        var hash = predecessor.Value.GetProperty("hash").GetString()!;
                        var type = predecessor.Value.GetProperty("type").GetString()!;
                        predecessors = predecessors.Add(new PredecessorSingle(predecessor.Name, new FactReference(type, hash)));
                        break;
                    case JsonValueKind.Array:
                        var factReferences = ImmutableList<FactReference>.Empty;
                        foreach (var factReference in predecessor.Value.EnumerateArray())
                        {
                            hash = factReference.GetProperty("hash").GetString()!;
                            type = factReference.GetProperty("type").GetString()!;
                            factReferences = factReferences.Add(new FactReference(type, hash));
                        }
                        predecessors = predecessors.Add(new PredecessorMultiple(predecessor.Name, factReferences));
                        break;
                }
            }
            return predecessors;
        }

        Task IStore.AcknowledgeQueue(ImmutableList<QueuedFact> facts)
        {
            if (facts.IsEmpty)
            {
                return Task.CompletedTask;
            }

            // Delete the rows for the facts that were sent. A sender that holds
            // some facts back no longer sends a prefix of the queue, so it names
            // the facts it sent rather than a position in it.
            connFactory.WithTxn(
                (conn, id) =>
                {
                    foreach (var fact in facts)
                    {
                        var factId = getFactId(conn, fact.Reference);
                        if (factId != "")
                        {
                            conn.ExecuteNonQuery(
                                @"DELETE FROM outbound_queue WHERE fact_id = @0",
                                factId);
                        }
                    }

                    // A row whose fact has been purged cannot be named by its
                    // reference, because nothing maps the reference back to a
                    // fact ID. Left in place it would be read and sent on every
                    // attempt and never acknowledged, so the queue would stop
                    // draining. The bookmark used to delete it as a side effect
                    // of acknowledging a later fact.
                    conn.ExecuteNonQuery(@"
                        DELETE FROM outbound_queue
                        WHERE NOT EXISTS (
                            SELECT 1 FROM fact f WHERE f.fact_id = outbound_queue.fact_id
                        )
                    ");

                    return 0;
                },
                true
            );

            return Task.CompletedTask;
        }

        public Task SetQueueBookmark(string bookmark)
        {
            // Delete rows from the outbound_queue table where fact_id is less than or equal to the new bookmark.
            connFactory.WithTxn(
                (conn, id) =>
                {
                    string sql;

                    // Delete rows from the outbound_queue table where fact_id is less than or equal to the new bookmark.
                    if (int.TryParse(bookmark, out int lastFactId))
                    {
                        sql = $@"
                            DELETE FROM outbound_queue
                            WHERE fact_id <= {lastFactId}
                        ";
                        conn.ExecuteNonQuery(sql);
                    }

                    return 0;
                },
                true
            );

            return Task.CompletedTask;
        }

        public Task<IEnumerable<Fact>> GetAllFacts()
        {
            var factsFromDb = connFactory.WithConn(
                (conn, id) =>
                {
                    string sql;
                    sql = $@"
                        SELECT f.fact_id, f.hash, f.data, t.name, p.public_key, s.signature
                        FROM fact f
                        JOIN fact_type t
                            ON f.fact_type_id = t.fact_type_id
                        LEFT JOIN signature s
                            ON s.fact_id = f.fact_id
                        LEFT JOIN public_key p
                            ON p.public_key_id = s.public_key_id
                    ";
                    return conn.ExecuteQuery<FactWithIdAndSignatureFromDb>(sql);
                },
                true
            );

            var envelopes = factsFromDb.Deserialize();
            var facts = envelopes.Select(envelope => envelope.Fact);
            return Task.FromResult(facts);
        }

        /// <summary>
        /// Deletes the descendants of every root a purge condition selects, sparing the
        /// triggers of every condition on that root's type.
        /// </summary>
        /// <remarks>
        /// A trigger of one condition is a descendant of the root, so it is a target of
        /// every other condition on the same type. Running each condition on its own
        /// therefore deleted the triggers of all the others. The conditions on one type are
        /// run as a group instead: each contributes the facts it spares, each contributes
        /// its targets, and the difference is what the purge deletes.
        /// </remarks>
        public Task Purge(ImmutableList<Specification> purgeConditions)
        {
            var groups = purgeConditions
                .GroupBy(specification => specification.Givens.Single().Label.Type);
            foreach (var group in groups)
            {
                var statements = ImmutableList.CreateBuilder<(
                    (string sql, ImmutableList<object> parameters) spare,
                    (string sql, ImmutableList<object> parameters) target)>();
                foreach (var specification in group)
                {
                    var description = BuildPurgeDescription(specification);
                    if (!description.QueryDescription.IsSatisfiable())
                    {
                        continue;
                    }

                    statements.Add((
                        SpareSqlFromSpecification(description),
                        PurgeSqlFromSpecification(description)
                    ));
                }
                if (statements.Count == 0)
                {
                    continue;
                }

                var groupStatements = statements.ToImmutable();
                connFactory.WithTxn((conn, i) =>
                {
                    PreparePurgeTables(conn);
                    foreach (var statement in groupStatements)
                    {
                        conn.ExecuteNonQuery(statement.spare.sql, statement.spare.parameters.ToArray());
                    }
                    foreach (var statement in groupStatements)
                    {
                        conn.ExecuteNonQuery(statement.target.sql, statement.target.parameters.ToArray());
                    }
                    conn.ExecuteNonQuery(RemoveSparedPurgeTargetsSql);
                    DeletePurgeTargets(conn);
                    return 0;
                });
            }
            return Task.CompletedTask;
        }

        private ResultDescription BuildPurgeDescription(Specification specification)
        {
            var label = specification.Givens.Single().Label;
            var givenTuple = FactReferenceTuple.Empty
                .Add(label.Name, new FactReference(label.Type, "xxxx"));
            var factTypes = LoadFactTypesFromSpecification(specification);
            var factTypeMap = factTypes.Select(factType => KeyValuePair.Create(factType.name, factType.fact_type_id)).ToImmutableDictionary();

            var roles = LoadRolesFromSpecification(specification, factTypes);
            var roleMap = roles
                .GroupBy(
                    role => role.defining_fact_type_id,
                    role => KeyValuePair.Create(role.name, role.role_id)
                )
                .Select(
                    pair => KeyValuePair.Create(pair.Key, pair.ToImmutableDictionary())
                )
                .ToImmutableDictionary();

            var descriptionBuilder = new ResultDescriptionBuilder(factTypeMap, roleMap);

            return descriptionBuilder.Build(givenTuple, specification);
        }

        /// <summary>
        /// The roots a purge condition selects, each with the facts that triggered it.
        /// </summary>
        /// <remarks>
        /// The target query and the spare query both read this, and both are generated for
        /// every condition in a group, so the parameters a caller binds are the same for
        /// either one.
        /// </remarks>
        private (string cte, ImmutableList<object> parameters, int triggerCount) CandidatesCteFromSpecification(ResultDescription description)
        {
            var queryDescription = description.QueryDescription;
            if (queryDescription.ExistentialConditions.Count > 0)
            {
                throw new ArgumentException("Purge conditions should not have existential conditions");
            }

            var columns = queryDescription.Outputs
                .Select((label, index) => $"f{label.FactIndex}.fact_id as trigger{index + 1}")
                .Join(", ");
            var firstEdge = queryDescription.Edges.First();
            var predecessorInput = queryDescription.Inputs.Find(input => input.FactIndex == firstEdge.PredecessorFactIndex);
            var successorInput = queryDescription.Inputs.Find(input => input.FactIndex == firstEdge.SuccessorFactIndex);
            var firstFactIndex = predecessorInput != null ? predecessorInput.FactIndex : successorInput!.FactIndex;
            var writtenFactIndexes = new HashSet<int> { firstFactIndex };
            var joins = GenerateJoins(queryDescription.Edges, writtenFactIndexes);
            var inputWhereClauses = queryDescription.Inputs
                .Select(input => $"f{input.FactIndex}.fact_type_id = ?{input.FactTypeParameter}")
                .Join(" AND ");

            var cte = $@"
WITH candidates AS (
    SELECT
        f{firstFactIndex}.fact_id as purge_root,
        {columns}
    FROM fact f{firstFactIndex}
    {joins.Join("")}
    WHERE {inputWhereClauses}
)";
            var parameters = queryDescription.Parameters.RemoveAt(1);

            return (cte, parameters, queryDescription.Outputs.Count);
        }

        /// <summary>
        /// Every strict descendant of every root this condition selects.
        /// </summary>
        /// <remarks>
        /// Which of them survive is not decided here. A target spares the triggers of every
        /// condition on its root's type, and this query sees only one condition, so the
        /// sparing is left to <see cref="SpareSqlFromSpecification"/> and applied to the
        /// collected targets of the whole group.
        /// </remarks>
        private (string sql, ImmutableList<object> parameters) PurgeSqlFromSpecification(ResultDescription description)
        {
            var (cte, parameters, _) = CandidatesCteFromSpecification(description);

            var sql = cte + @"
INSERT OR IGNORE INTO purge_targets (fact_id)
SELECT a.fact_id
FROM ancestor a
JOIN candidates c
    ON c.purge_root = a.ancestor_fact_id;";

            return (sql, parameters);
        }

        /// <summary>
        /// The triggers this condition finds, together with their ancestors.
        /// </summary>
        /// <remarks>
        /// A fact collected here survives the purge of the group, whichever condition
        /// selected the root it descends from. The root itself is among them, as an ancestor
        /// of its own triggers.
        /// </remarks>
        private (string sql, ImmutableList<object> parameters) SpareSqlFromSpecification(ResultDescription description)
        {
            var (cte, parameters, triggerCount) = CandidatesCteFromSpecification(description);

            var spared = Enumerable.Range(1, triggerCount)
                .SelectMany(index => new[]
                {
                    $"SELECT c.trigger{index} as fact_id\n    FROM candidates c",
                    $"SELECT a.ancestor_fact_id as fact_id\n    FROM ancestor a\n    JOIN candidates c\n        ON a.fact_id = c.trigger{index}"
                })
                .Join("\n    UNION\n    ");

            var sql = cte + $@"
INSERT OR IGNORE INTO purge_spared (fact_id)
    {spared};";

            return (sql, parameters);
        }

        private static ImmutableList<string> GenerateJoins(ImmutableList<EdgeDescription> edges, HashSet<int> writtenFactIndexes)
        {
            var joins = ImmutableList<string>.Empty;
            var remainingEdges = edges;
            while (remainingEdges.Count > 0)
            {
                // Find an edge for which either a predecessor or successor fact has been written.
                var edgeIndex = remainingEdges.FindIndex(edge =>
                    writtenFactIndexes.Contains(edge.PredecessorFactIndex) ||
                    writtenFactIndexes.Contains(edge.SuccessorFactIndex)
                );

                // If no such edge exists, then the graph is not connected.
                if (edgeIndex < 0)
                {
                    throw new ArgumentException("The specification is not connected");
                }

                // Write the edge.
                var edge = remainingEdges[edgeIndex];
                remainingEdges = remainingEdges.RemoveAt(edgeIndex);

                if (writtenFactIndexes.Contains(edge.PredecessorFactIndex))
                {
                    if (writtenFactIndexes.Contains(edge.SuccessorFactIndex))
                    {
                        joins = joins.Add(
                            $" JOIN edge e{edge.EdgeIndex}" +
                            $" ON e{edge.EdgeIndex}.predecessor_fact_id = f{edge.PredecessorFactIndex}.fact_id" +
                            $" AND e{edge.EdgeIndex}.successor_fact_id = f{edge.SuccessorFactIndex}.fact_id" +
                            $" AND e{edge.EdgeIndex}.role_id = ?{edge.RoleParameter - 1}"
                        );
                    }
                    else
                    {
                        joins = joins.Add(
                            $" JOIN edge e{edge.EdgeIndex}" +
                            $" ON e{edge.EdgeIndex}.predecessor_fact_id = f{edge.PredecessorFactIndex}.fact_id" +
                            $" AND e{edge.EdgeIndex}.role_id = ?{edge.RoleParameter - 1}"
                        );
                        joins = joins.Add(
                            $" JOIN fact f{edge.SuccessorFactIndex}" +
                            $" ON f{edge.SuccessorFactIndex}.fact_id = e{edge.EdgeIndex}.successor_fact_id"
                        );
                        writtenFactIndexes.Add(edge.SuccessorFactIndex);
                    }
                }
                else if (writtenFactIndexes.Contains(edge.SuccessorFactIndex))
                {
                    joins = joins.Add(
                        $" JOIN edge e{edge.EdgeIndex}" +
                        $" ON e{edge.EdgeIndex}.successor_fact_id = f{edge.SuccessorFactIndex}.fact_id" +
                        $" AND e{edge.EdgeIndex}.role_id = ?{edge.RoleParameter - 1}"
                    );
                    joins = joins.Add(
                        $" JOIN fact f{edge.PredecessorFactIndex}" +
                        $" ON f{edge.PredecessorFactIndex}.fact_id = e{edge.EdgeIndex}.predecessor_fact_id"
                    );
                    writtenFactIndexes.Add(edge.PredecessorFactIndex);
                }
                else
                {
                    throw new ArgumentException("Neither predecessor nor successor fact has been written");
                }
            }
            return joins;
        }

        public Task PurgeDescendants(FactReference purgeRoot, ImmutableList<FactReference> triggers)
        {
            var factTypes = LoadFactTypesFromReferences(new[] { purgeRoot }.Concat(triggers).ToImmutableList())
                .ToImmutableDictionary(ft => ft.name, ft => ft.fact_type_id);
            if (!factTypes.ContainsKey(purgeRoot.Type) || triggers.Any(t => !factTypes.ContainsKey(t.Type)))
            {
                return Task.CompletedTask;
            }

            var parameters = new List<object>
            {
                factTypes[purgeRoot.Type],
                purgeRoot.Hash
            };
            parameters.AddRange(triggers.SelectMany(t => new object[] { factTypes[t.Type], t.Hash }));

            var purgeCommand = PurgeDescendantsSql(triggers.Count);

            connFactory.WithTxn(
                (conn, id) =>
                {
                    CollectPurgeTargets(conn, purgeCommand, parameters.ToArray());
                    DeletePurgeTargets(conn);
                    return 0;
                },
                true
            );

            return Task.CompletedTask;
        }

        private string PurgeDescendantsSql(int triggerCount)
        {
            var whereClause = "    WHERE (t.fact_type_id = ?3 AND t.hash = ?4)\n";
            for (int i = 1; i < triggerCount; i++)
            {
                whereClause += $"        OR (t.fact_type_id = ?{i * 2 + 3} AND t.hash = ?{i * 2 + 4})\n";
            }

            var sql =
                "WITH purge_root AS (\n" +
                "    SELECT pr.fact_id\n" +
                "    FROM fact pr\n" +
                "    WHERE pr.fact_type_id = ?1\n" +
                "        AND pr.hash = ?2\n" +
                "), triggers AS (\n" +
                "    SELECT t.fact_id\n" +
                "    FROM fact t\n" +
                whereClause +
                "), triggers_and_ancestors AS (\n" +
                "    SELECT t.fact_id\n" +
                "    FROM triggers t\n" +
                "    UNION\n" +
                "    SELECT a.ancestor_fact_id\n" +
                "    FROM ancestor a\n" +
                "    JOIN triggers t\n" +
                "        ON a.fact_id = t.fact_id\n" +
                "), targets AS (\n" +
                "    SELECT a.fact_id\n" +
                "    FROM ancestor a\n" +
                "    JOIN purge_root pr\n" +
                "        ON a.ancestor_fact_id = pr.fact_id\n" +
                "    WHERE a.fact_id NOT IN (SELECT * FROM triggers_and_ancestors)\n" +
                ")\n" +
                "INSERT OR IGNORE INTO purge_targets (fact_id)\n" +
                "SELECT fact_id FROM targets\n";
            return sql;
        }

        // A fact's edges, ancestors, signatures and savers are all
        // derived from the fact. The schema declares no foreign keys and nothing
        // enables PRAGMA foreign_keys, so a purge has to delete those rows
        // itself. Otherwise they outlive the fact, and because fact_id is a
        // PRIMARY KEY without AUTOINCREMENT, SQLite hands the id of the deleted
        // fact to the next fact saved, which then inherits the rows left behind.
        //
        // The queries that find the targets read the very tables these deletes
        // empty, so the targets are collected into a temporary table first and the
        // deletes run from that. The whole sequence runs in one transaction.
        private const string CreatePurgeTargetsSql = @"
            CREATE TEMP TABLE IF NOT EXISTS purge_targets (
                fact_id INTEGER NOT NULL PRIMARY KEY
            )";

        private const string ClearPurgeTargetsSql = @"DELETE FROM purge_targets";

        // The facts a purge spares: the triggers of every purge condition on the root's
        // type, and their ancestors. Collected before the targets, because a trigger of one
        // condition is a target of every other condition on the same type.
        private const string CreatePurgeSparedSql = @"
            CREATE TEMP TABLE IF NOT EXISTS purge_spared (
                fact_id INTEGER NOT NULL PRIMARY KEY
            )";

        private const string ClearPurgeSparedSql = @"DELETE FROM purge_spared";

        private const string RemoveSparedPurgeTargetsSql = @"
            DELETE FROM purge_targets
                WHERE fact_id IN (SELECT fact_id FROM purge_spared)";

        private static readonly ImmutableList<string> DeletePurgeTargetsSql = ImmutableList.Create(
            @"DELETE FROM edge
                WHERE successor_fact_id IN (SELECT fact_id FROM purge_targets)
                    OR predecessor_fact_id IN (SELECT fact_id FROM purge_targets)",
            @"DELETE FROM ancestor
                WHERE fact_id IN (SELECT fact_id FROM purge_targets)
                    OR ancestor_fact_id IN (SELECT fact_id FROM purge_targets)",
            @"DELETE FROM signature
                WHERE fact_id IN (SELECT fact_id FROM purge_targets)",
            @"DELETE FROM fact_saver
                WHERE fact_id IN (SELECT fact_id FROM purge_targets)",
            @"DELETE FROM fact
                WHERE fact_id IN (SELECT fact_id FROM purge_targets)"
        );

        private static void PreparePurgeTables(Conn conn)
        {
            conn.ExecuteNonQuery(CreatePurgeTargetsSql);
            conn.ExecuteNonQuery(ClearPurgeTargetsSql);
            conn.ExecuteNonQuery(CreatePurgeSparedSql);
            conn.ExecuteNonQuery(ClearPurgeSparedSql);
        }

        private static void CollectPurgeTargets(Conn conn, string sql, object[] parameters)
        {
            PreparePurgeTables(conn);
            conn.ExecuteNonQuery(sql, parameters);
        }

        private static void DeletePurgeTargets(Conn conn)
        {
            foreach (var sql in DeletePurgeTargetsSql)
            {
                conn.ExecuteNonQuery(sql);
            }
        }
    }
}
