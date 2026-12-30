using Jinaga.DefaultImplementations;
using Jinaga.Authorization;
using Jinaga.Content;
using Jinaga.Facts;
using Jinaga.Http;
using Jinaga.Managers;
using Jinaga.Projections;
using Jinaga.Services;
using Jinaga.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;

namespace Jinaga
{
    /// <summary>
    /// Options for creating a Jinaga client.
    /// </summary>
    public class JinagaClientOptions
    {
        /// <summary>
        /// http://localhost:8080/jinaga/
        /// </summary>
        public static Uri DefaultReplicatorEndpoint = new Uri("http://localhost:8080/jinaga/");

        /// <summary>
        /// The endpoint of the Jinaga replicator, or null for local operation.
        /// </summary>
        public Uri? HttpEndpoint { get; set; }

        /// <summary>
        /// The strategy to use for authenticating with the Jinaga replicator.
        ///
        /// An object that also implements <see cref="IIdentitySource"/> tells the client
        /// who is logged in. The client then records which users saved each fact it queues,
        /// and holds a queued fact back while a user who did not save it is logged in, rather
        /// than uploading it under their token.
        ///
        /// A <see cref="User"/> fact is the one exemption, and is never held. It has no
        /// predecessors, so no rule can tie it to a set of authors other than the user it
        /// names, and the usual rule admits it from anyone. It travels under whoever is
        /// logged in, so one user's fact about a user another user introduced is not held
        /// behind that user's return.
        ///
        /// Two consequences follow. A queued fact of any other type that another user saved
        /// is held until one of its savers logs in again, even where the application's rule
        /// for that type admits anyone. And a replicator whose rule for <see cref="User"/>
        /// names only that user, rather than admitting anyone, refuses another user's
        /// <see cref="User"/> fact on upload.
        /// </summary>
        public IHttpAuthenticationProvider? HttpAuthenticationProvider { get; set; }

        /// <summary>
        /// Configuration for retry behavior when network connections fail.
        /// </summary>
        public RetryConfiguration RetryConfiguration { get; set; } = new RetryConfiguration();

        /// <summary>
        /// A factory configured for logging.
        /// If not provided, logging is disabled.
        /// </summary>
        public ILoggerFactory? LoggerFactory { get; set; }

        /// <summary>
        /// A set of conditions that determine whether a fact can be purged.
        /// </summary>
        public Func<PurgeConditions, PurgeConditions>? PurgeConditions { get; set; }

        /// <summary>
        /// The fact types that carry an object, and the limits on the objects they carry.
        ///
        /// This is the same builder the application's JinagaConfig hands to
        /// <see cref="ContentRules.Describe"/> for the content section of its policy, so the
        /// client and the replicator read one declaration rather than two that can disagree.
        /// It is how the client finds the field that holds an object's content hash.
        /// </summary>
        public Func<ContentRules, ContentRules>? Content { get; set; }

        /// <summary>
        /// The delay in milliseconds before processing the outgoing queue.
        /// This allows multiple facts saved in quick succession to be processed in a single network operation.
        /// Default is 100ms. Set to 0 for immediate processing (no batching).
        /// </summary>
        public int QueueProcessingDelay { get; set; } = 100;

        /// <summary>
        /// The maximum number of facts to process in a single batch.
        /// Default is 1000.
        /// </summary>
        public int MaxBatchSize { get; set; } = 1000;
    }

    /// <summary>
    /// The state of user authentication.
    /// </summary>
    public enum JinagaAuthenticationState
    {
        /// <summary>
        /// The user is not authenticated.
        /// </summary>
        NotAuthenticated,
        /// <summary>
        /// The user is authenticated.
        /// </summary>
        Authenticated,
        /// <summary>
        /// The user was authenticated, but the authentication has expired.
        /// Inform the user that they need to log in again.
        /// </summary>
        AuthenticationExpired
    }

    /// <summary>
    /// Information about Jinaga background processes.
    /// </summary>
    public class JinagaStatus
    {
        public static readonly JinagaStatus Default = new JinagaStatus(false, null, false, null, 0, 0, JinagaAuthenticationState.NotAuthenticated);

        /// <summary>
        /// Reports no held facts. A status built this way says nothing about the facts the
        /// queue is holding for another user; use the overload that takes a held length.
        /// </summary>
        public JinagaStatus(bool isLoading, Exception? lastLoadError, bool isSaving, Exception? lastSaveError, int queueLength, JinagaAuthenticationState authenticationState)
            : this(isLoading, lastLoadError, isSaving, lastSaveError, queueLength, 0, authenticationState)
        {
        }

        public JinagaStatus(bool isLoading, Exception? lastLoadError, bool isSaving, Exception? lastSaveError, int queueLength, int heldLength, JinagaAuthenticationState authenticationState)
        {
            IsLoading = isLoading;
            LastLoadError = lastLoadError;
            IsSaving = isSaving;
            LastSaveError = lastSaveError;
            QueueLength = queueLength;
            HeldLength = heldLength;
            AuthenticationState = authenticationState;
        }

        /// <summary>
        /// True if the client is currently loading facts from the remote replicator.
        /// </summary>
        public bool IsLoading { get; }
        /// <summary>
        /// The last error that occurred while loading facts from the remote replicator.
        /// </summary>
        public Exception? LastLoadError { get; }

        /// <summary>
        /// True if the client is currently saving facts to the remote replicator.
        /// </summary>
        public bool IsSaving { get; }
        /// <summary>
        /// The last error that occurred while saving facts to the remote replicator.
        /// </summary>
        public Exception? LastSaveError { get; }
        /// <summary>
        /// The number of queued facts the client can send under the user who is logged in now.
        ///
        /// A fact the queue is holding for another user is not one of them, and is counted in
        /// <see cref="HeldLength"/> instead. So a queue that holds nothing but held facts
        /// reports a queue length of zero and a held length above zero.
        /// </summary>
        public int QueueLength { get; }
        /// <summary>
        /// The number of queued facts the client is holding for a user who is not logged in
        /// now, counted the same way the queue decides what to send.
        ///
        /// A held fact stays on this device until one of the users who saved it logs in here
        /// again. For the counts an application needs before logging a user out, call
        /// <see cref="JinagaClient.GetUnsentFacts(CancellationToken)"/>.
        /// </summary>
        public int HeldLength { get; }
        /// <summary>
        /// The state of user authentication.
        /// </summary>
        public JinagaAuthenticationState AuthenticationState { get; }

        public JinagaStatus WithLoadStatus(bool isLoading, Exception? lastLoadError)
        {
            return new JinagaStatus(isLoading, lastLoadError, IsSaving, LastSaveError, QueueLength, HeldLength, AuthenticationState);
        }

        /// <summary>
        /// Keeps the held length this status already carries. Use the overload that takes one
        /// to report both lengths from the same classification of the queue.
        /// </summary>
        public JinagaStatus WithSaveStatus(bool isSaving, Exception? lastSaveError, int queueLength)
        {
            return new JinagaStatus(IsLoading, LastLoadError, isSaving, lastSaveError, queueLength, HeldLength, AuthenticationState);
        }

        public JinagaStatus WithSaveStatus(bool isSaving, Exception? lastSaveError, int queueLength, int heldLength)
        {
            return new JinagaStatus(IsLoading, LastLoadError, isSaving, lastSaveError, queueLength, heldLength, AuthenticationState);
        }

        public JinagaStatus WithAuthenticationState(JinagaAuthenticationState authenticationState)
        {
            return new JinagaStatus(IsLoading, LastLoadError, IsSaving, LastSaveError, QueueLength, HeldLength, authenticationState);
        }
    }

    public delegate void JinagaStatusChanged(JinagaStatus status);

    /// <summary>
    /// Provides access to Jinaga facts and results.
    /// Treat this object as a singleton.
    /// </summary>
    public class JinagaClient : IJinagaClient, IAsyncDisposable
    {
        /// <summary>
        /// Creates a Jinaga client with no persistent storage or network connection.
        /// </summary>
        /// <returns>A Jinaga client</returns>
        public static JinagaClient Create()
        {
            return Create(_ => { });
        }

        /// <summary>
        /// Creates a Jinaga client using the provided configuration.
        /// </summary>
        /// <param name="configure">Lambda that sets properties on the options object.</param>
        /// <returns>A Jinaga client</returns>
        public static JinagaClient Create(Action<JinagaClientOptions> configure)
        {
            var options = new JinagaClientOptions();
            configure(options);
            var loggerFactory = options.LoggerFactory ?? NullLoggerFactory.Instance;
            IStore store = new MemoryStore();
            INetwork network = options.HttpEndpoint == null
                ? (INetwork)new LocalNetwork()
                : new HttpNetwork(options.HttpEndpoint, options.HttpAuthenticationProvider, loggerFactory, options.RetryConfiguration);
            var purgeConditions = CreatePurgeConditions(options);
            return new JinagaClient(store, network, purgeConditions, loggerFactory, options);
        }

        private static ImmutableList<Specification> CreatePurgeConditions(JinagaClientOptions options)
        {
            if (options.PurgeConditions == null)
            {
                return ImmutableList<Specification>.Empty;
            }
            else
            {
                var purgeConditions = options.PurgeConditions(PurgeConditions.Empty);
                return purgeConditions.Validate();
            }
        }

        private readonly FactManager factManager;
        private readonly NetworkManager networkManager;
        private readonly INetwork network;
        private readonly ContentRules contentRules;
        private readonly ILogger<JinagaClient> logger;

        private bool disposed = false;

        /// <summary>
        /// Event that fires when the status of the client changes.
        /// </summary>
        public event JinagaStatusChanged OnStatusChanged
        {
            add
            {
                networkManager.OnStatusChanged += value;
            }
            remove
            {
                networkManager.OnStatusChanged -= value;
            }
        }

        /// <summary>
        /// Raised once for every decision a replicator reports about a feed, whether the
        /// decision was authorized, reactive, or denied, and for every <see cref="Query{TFact, TProjection}(Specification{TFact, TProjection}, TFact, CancellationToken)"/>,
        /// <see cref="Watch{TFact, TProjection}(Specification{TFact, TProjection}, TFact, Action{TProjection})"/>
        /// and <see cref="Subscribe{TFact, TProjection}(Specification{TFact, TProjection}, TFact, Action{TProjection})"/>
        /// that asks for one.
        /// </summary>
        /// <remarks>
        /// An exception a handler throws is logged and does not reach the caller that asked for facts.
        /// </remarks>
        public event DistributionDiagnosticHandler OnDistributionDiagnostic
        {
            add
            {
                networkManager.OnDistributionDiagnostic += value;
            }
            remove
            {
                networkManager.OnDistributionDiagnostic -= value;
            }
        }

        /// <summary>
        /// Use factory methods such as JinagaClient.Create or
        /// JinagaSQLiteClient.Create instead of this constructor.
        /// </summary>
        /// <param name="store">A strategy to store facts locally</param>
        /// <param name="network">A strategy to communicate with a remote replicator</param>
        /// <param name="loggerFactory">A factory configured for logging</param>
        public JinagaClient(IStore store, INetwork network, ImmutableList<Specification> purgeConditions, ILoggerFactory loggerFactory, JinagaClientOptions options)
            : this(store, network, purgeConditions, loggerFactory, options, null, null)
        {
        }

        /// <summary>
        /// Creates a client that checks each save against the given authorization engine, as the
        /// given user.
        ///
        /// <c>Jinaga.UnitTest</c> is the only caller that passes an engine, so that a test can
        /// observe a rule refusing a fact. Every other client passes none, and leaves
        /// authorization to the replicator.
        /// </summary>
        internal JinagaClient(IStore store, INetwork network, ImmutableList<Specification> purgeConditions, ILoggerFactory loggerFactory, JinagaClientOptions options, AuthorizationEngine? authorizationEngine, User? authorizingUser)
        {
            // The authentication provider is the only place a current user comes from.
            // Reading it from the same object that sets the upload token is what keeps
            // the recorded saver and the token from naming different users.
            var identitySource = options.HttpAuthenticationProvider as IIdentitySource;
            networkManager = new NetworkManager(network, store, loggerFactory, async (graph, cancellationToken) =>
            {
                if (factManager != null)
                {
                    await factManager.SaveAndNotify(graph, false, null, cancellationToken).ConfigureAwait(false);
                }
            }, options.MaxBatchSize, identitySource);
            factManager = new FactManager(store, networkManager, purgeConditions, loggerFactory, options.QueueProcessingDelay, authorizationEngine, authorizingUser, identitySource);
            this.network = network;
            // The builder is run once, here, so that an invalid declaration is refused when the
            // client is created rather than on the first upload.
            contentRules = options.Content == null
                ? ContentRules.Empty
                : options.Content(ContentRules.Empty);
            logger = loggerFactory.CreateLogger<JinagaClient>();

            Local = new LocalJinagaClient(factManager, loggerFactory);
            Internal = new JinagaInternal(store);
        }

        /// <summary>
        /// Operate on the local store without making a network connection.
        /// </summary>
        public LocalJinagaClient Local { get; }

        /// <summary>
        /// Provides internal methods for exporting the SQLite store contents.
        /// </summary>
        public JinagaInternal Internal { get; }

        /// <summary>
        /// Get information about the logged in user.
        /// </summary>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>The user fact and profile information from the identity provider</returns>
        public async Task<(User user, UserProfile profile)> Login(CancellationToken cancellationToken = default)
        {
            try
            {
                logger.LogInformation("Login starting");

                var (graph, profile) = await factManager.Login(cancellationToken);
                var user = factManager.Deserialize<User>(graph, graph.Last);

                logger.LogInformation("Login succeeded for {DisplayName}", profile.DisplayName);

                return (user, profile);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Login failed");
                throw;
            }
        }

        /// <summary>
        /// Create some facts owned by a single-use principal. A key pair is
        /// generated for the principal and used to sign the facts. The private
        /// key is discarded after the facts are saved.
        /// </summary>
        /// <typeparam name="T">The type to return from the function</typeparam>
        /// <param name="func">A function that saves a set of facts and returns one or more of them</param>
        /// <returns>The result of the function</returns>
        public async Task<T> SingleUse<T>(Func<User, Task<T>> func)
        {
            try
            {
                var graph = await factManager.BeginSingleUse().ConfigureAwait(false);
                var principal = factManager.Deserialize<User>(graph, graph.Last);
                return await func(principal).ConfigureAwait(false);
            }
            finally
            {
                factManager.EndSingleUse();
            }
        }

        /// <summary>
        /// Counts the facts waiting in the outbound queue, as the queue stands when this is
        /// called and for the user who is logged in now. Reads the local store only, and makes
        /// no network call, so it answers while the device is offline.
        ///
        /// Two things an application does with it:
        ///
        /// <list type="bullet">
        /// <item><description>
        /// <b>Before logging a user out</b>, warn them when
        /// <see cref="UnsentFacts.SavedByCurrentUser"/> is above zero. Those facts have not
        /// reached the replicator, and logging out does not discard them. Once another user
        /// logs in on this device, each one is held here until the user who saved it logs in
        /// again, which may be never, and nothing uploads it in the meantime.
        /// </description></item>
        /// <item><description>
        /// <b>While a user is logged in</b>, show <see cref="UnsentFacts.Held"/> so the user
        /// knows the device is holding facts another user saved. A device that is wiped,
        /// reset or handed on while that count is above zero loses them.
        /// </description></item>
        /// </list>
        ///
        /// <see cref="JinagaStatus.HeldLength"/> reports the same held count on every status
        /// change, for an application that follows <see cref="OnStatusChanged"/> instead. Both
        /// come from the same classification of the queue that decides what a save sends.
        /// </summary>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>The three counts, over the facts the queue holds now</returns>
        public Task<UnsentFacts> GetUnsentFacts(CancellationToken cancellationToken = default)
        {
            return networkManager.GetUnsentFacts(cancellationToken);
        }

        /// <summary>
        /// If any facts are in the queue, send them to the replicator.
        /// </summary>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>Resolved when the queue has been emptied</returns>
        public async Task Push(CancellationToken cancellationToken = default)
        {
            try
            {
                logger.LogInformation("Push starting");

                await factManager.Push(cancellationToken).ConfigureAwait(false);

                logger.LogInformation("Push succeeded");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Push failed");
                throw;
            }
        }

        /// <summary>
        /// Process a new fact.
        /// The fact is stored locally and queued for sending upstream.
        /// Active observers are notified to update the user interface.
        ///
        /// A client created by <c>Jinaga.UnitTest</c> with authorization rules checks the fact
        /// against them first, and refuses it as the replicator would; see
        /// <see cref="Jinaga.Authorization.AuthorizationException"/>. Every other client stores
        /// the fact unchecked and leaves authorization to the replicator.
        /// </summary>
        /// <typeparam name="TFact">The type of the new fact</typeparam>
        /// <param name="prototype">The new fact</param>
        /// <returns>A copy of the fact as saved</returns>
        /// <exception cref="ArgumentNullException">If the fact is null</exception>
        /// <exception cref="Jinaga.Authorization.AuthorizationException">
        /// Under <c>Jinaga.UnitTest</c>, if the rules do not permit the configured user to author
        /// the fact. Nothing is stored.
        /// </exception>
        public async Task<TFact> Fact<TFact>(TFact prototype) where TFact : class
        {
            try
            {
                logger.LogInformation("Fact creation starting");

                if (prototype == null)
                {
                    throw new ArgumentNullException(nameof(prototype));
                }

                var graph = factManager.Serialize(prototype);
                using (var source = new CancellationTokenSource())
                {
                    var token = source.Token;
                    await factManager.Save(graph, token).ConfigureAwait(false);
                }

                var fact = factManager.Deserialize<TFact>(graph, graph.Last);

                logger.LogInformation("Fact creation succeeded");

                return fact;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Fact creation failed");
                throw;
            }
        }

        /// <summary>
        /// Compute the hash of a fact.
        /// </summary>
        /// <typeparam name="TFact">The type of the fact</typeparam>
        /// <param name="fact">The fact of which to compute the hash</param>
        /// <returns>Base 64 encoded SHA-512 hash of the fact</returns>
        public string Hash<TFact>(TFact fact)
        {
            var graph = Graph(fact);
            return graph.Last.Hash;
        }

        /// <summary>
        /// Get the graph of a fact. It is rare for an application to need this.
        /// </summary>
        /// <typeparam name="TFact">The type of the fact</typeparam>
        /// <param name="fact">The fact of which to get the graph</param>
        /// <returns>The graph of the fact</returns>
        public FactGraph Graph<TFact>(TFact fact)
        {
            if (fact == null)
            {
                throw new ArgumentNullException(nameof(fact));
            }

            var graph = factManager.Serialize(fact);
            return graph;
        }

        /// <summary>
        /// Store the object of a content-bearing fact in the replicator, under the fact's type
        /// and hash.
        /// </summary>
        /// <remarks>
        /// The fact itself goes first. This pushes the outgoing queue before sending the object,
        /// because a replicator stores an object only beside the fact that names it, and would
        /// otherwise answer <c>fact_missing</c> for a fact still waiting in the queue.
        ///
        /// The object is sent as the media type the fact's declared media type field holds, or as
        /// <c>application/octet-stream</c> where the declaration names no such field or the field
        /// holds nothing. A replicator that was not told to accept that media type refuses the
        /// object, which is the report an application needs.
        ///
        /// The hash is not computed or checked here. The replicator checks that the object hashes
        /// to what the fact says, and an application fills that field in before it saves the fact.
        /// </remarks>
        /// <typeparam name="TFact">The type of the fact that names the object</typeparam>
        /// <param name="fact">The fact that names the object</param>
        /// <param name="content">
        /// The object's bytes, read as they are sent rather than buffered whole. The caller owns
        /// this stream and disposes it: the call leaves it open, and leaves it read to the end of
        /// the object, so that the caller can rewind it and read it again.
        /// </param>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <exception cref="InvalidOperationException">
        /// If the fact's type was not declared to carry an object in
        /// <see cref="JinagaClientOptions.Content"/>. Nothing is sent, because the replicator has
        /// not been told about the type either and would refuse the object.
        /// </exception>
        /// <exception cref="ContentRefusedException">
        /// If the replicator refused the object, carrying the refusal code it sent.
        /// </exception>
        public async Task UploadContent<TFact>(TFact fact, Stream content, CancellationToken cancellationToken = default)
            where TFact : class
        {
            if (content == null)
            {
                throw new ArgumentNullException(nameof(content));
            }

            // Serializing the fact names it the way the replicator addresses it, so the type the
            // declaration is looked up by and the type the object is stored under are one value.
            var graph = Graph(fact);
            var reference = graph.Last;
            var declaration = DeclarationOf(reference);

            await Push(cancellationToken).ConfigureAwait(false);

            string mediaType = MediaTypeOf(graph, reference, declaration);
            logger.LogTrace("Uploading the object of {factType} {hash} as {mediaType}", reference.Type, reference.Hash, mediaType);
            await network.UploadContent(reference.Type, reference.Hash, content, mediaType, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// The media type to send an object as, which the declaration's own media-type value
        /// resolves: the constant it states, what the field it names holds, or
        /// <see cref="ContentResult.UnknownMediaType"/> where it states neither.
        /// </summary>
        private static string MediaTypeOf(FactGraph graph, Facts.FactReference reference, ContentDeclaration declaration)
        {
            var fact = graph.GetFact(reference);
            return declaration.MediaType.Resolve(fieldName =>
                fact.GetFieldValue(fieldName) is Facts.FieldValueString text
                    ? text.StringValue
                    : null);
        }

        /// <summary>
        /// Read the object of a content-bearing fact from the replicator, proving access to it
        /// with a specification.
        /// </summary>
        /// <remarks>
        /// The replicator serves the object only when the distribution rules share
        /// <paramref name="proof"/>'s results with this client and those results include
        /// <paramref name="fact"/>. The proof is sent as the text a feed registration sends, so
        /// a specification that reads the fact is also the specification that proves access to
        /// its object.
        ///
        /// <para>
        /// The bytes are hashed as they are read, and the read that reaches the end of
        /// <see cref="ContentResult.Content"/> throws a
        /// <see cref="ContentHashMismatchException"/> if the digest is not the hash the fact
        /// names. Nothing is buffered whole, so an object larger than memory can be read, and a
        /// caller that stops before the end has verified nothing.
        /// </para>
        /// </remarks>
        /// <typeparam name="TGiven">The type of the starting point of the proof</typeparam>
        /// <typeparam name="TFact">The type of the fact that names the object</typeparam>
        /// <param name="proof">A specification whose results include the fact</param>
        /// <param name="given">The starting point of the proof</param>
        /// <param name="fact">The fact that names the object</param>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>The object's bytes, as they arrive, and the media type they were served as</returns>
        /// <exception cref="ArgumentNullException">If the proof, the given, or the fact is null</exception>
        /// <exception cref="InvalidOperationException">
        /// If the fact's type was not declared to carry an object in
        /// <see cref="JinagaClientOptions.Content"/>. Nothing is sent, because the replicator has
        /// not been told about the type either.
        /// </exception>
        /// <exception cref="ContentRefusedException">
        /// If the replicator refused the request, carrying the refusal code it sent. A proof the
        /// distribution rules do not share with the user is <c>forbidden</c>, whether or not the
        /// object is stored. If they do share it and the object has not been uploaded yet, the code
        /// is <c>not_uploaded</c>.
        /// </exception>
        public async Task<ContentResult> ReadContent<TGiven, TFact>(
            Specification<TGiven, TFact> proof,
            TGiven given,
            TFact fact,
            CancellationToken cancellationToken = default)
            where TGiven : class
            where TFact : class
        {
            if (proof == null)
            {
                throw new ArgumentNullException(nameof(proof));
            }
            if (given == null)
            {
                throw new ArgumentNullException(nameof(given));
            }

            var givenTuple = FactReferenceTuple.Empty
                .Add(proof.Givens[0].Label.Name, factManager.Serialize(given).Last);
            return await ReadDeclaredContent(fact, givenTuple, proof, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Read the object of a content-bearing fact from the replicator, proving access to it
        /// with a specification that takes two starting points.
        /// </summary>
        /// <remarks>
        /// This behaves exactly as
        /// <see cref="ReadContent{TGiven, TFact}(Specification{TGiven, TFact}, TGiven, TFact, CancellationToken)"/>,
        /// with both givens declared in the proof.
        /// </remarks>
        /// <typeparam name="TGiven1">The type of the first starting point of the proof</typeparam>
        /// <typeparam name="TGiven2">The type of the second starting point of the proof</typeparam>
        /// <typeparam name="TFact">The type of the fact that names the object</typeparam>
        /// <param name="proof">A specification whose results include the fact</param>
        /// <param name="given1">The first starting point of the proof</param>
        /// <param name="given2">The second starting point of the proof</param>
        /// <param name="fact">The fact that names the object</param>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>The object's bytes, as they arrive, and the media type they were served as</returns>
        /// <exception cref="ArgumentNullException">If the proof, either given, or the fact is null</exception>
        /// <exception cref="InvalidOperationException">
        /// If the fact's type was not declared to carry an object in
        /// <see cref="JinagaClientOptions.Content"/>.
        /// </exception>
        /// <exception cref="ContentRefusedException">
        /// If the replicator refused the request, carrying the refusal code it sent.
        /// </exception>
        public async Task<ContentResult> ReadContent<TGiven1, TGiven2, TFact>(
            Specification<TGiven1, TGiven2, TFact> proof,
            TGiven1 given1,
            TGiven2 given2,
            TFact fact,
            CancellationToken cancellationToken = default)
            where TGiven1 : class
            where TGiven2 : class
            where TFact : class
        {
            if (proof == null)
            {
                throw new ArgumentNullException(nameof(proof));
            }
            if (given1 == null)
            {
                throw new ArgumentNullException(nameof(given1));
            }
            if (given2 == null)
            {
                throw new ArgumentNullException(nameof(given2));
            }

            var givenTuple = FactReferenceTuple.Empty
                .Add(proof.Givens[0].Label.Name, factManager.Serialize(given1).Last)
                .Add(proof.Givens[1].Label.Name, factManager.Serialize(given2).Last);
            return await ReadDeclaredContent(fact, givenTuple, proof, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Requests an object and wraps it in the stream that verifies it. The declaration is
        /// resolved first, so an undeclared type fails here rather than drawing a refusal the
        /// application cannot act on.
        /// </summary>
        private async Task<ContentResult> ReadDeclaredContent<TFact>(
            TFact fact,
            FactReferenceTuple givenTuple,
            Projections.Specification proof,
            CancellationToken cancellationToken)
        {
            var graph = Graph(fact);
            var reference = graph.Last;
            var declaration = DeclarationOf(reference);
            string expectedHash = DeclaredHashOf(graph, reference, declaration);

            logger.LogTrace("Reading the object of {factType} {hash}", reference.Type, reference.Hash);
            var served = await network.ReadContent(reference.Type, reference.Hash, givenTuple, proof, cancellationToken)
                .ConfigureAwait(false);
            return new ContentResult(
                new VerifyingStream(served.Content, reference.Type, expectedHash),
                served.MediaType);
        }

        /// <summary>
        /// How a fact type was declared to carry an object.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// If the type was not declared. The replicator has not been told about it either, so
        /// the request would be refused; failing here keeps the report local.
        /// </exception>
        private ContentDeclaration DeclarationOf(Facts.FactReference reference)
        {
            var declaration = contentRules.DeclarationFor(reference.Type);
            if (declaration == null)
            {
                throw new InvalidOperationException(
                    $"The fact type {reference.Type} was not declared to carry content. " +
                    "Declare it in JinagaClientOptions.Content, as the application's JinagaConfig declares it for the replicator's policy.");
            }
            return declaration;
        }

        /// <summary>
        /// The content hash the fact names, read out of the field its declaration names. This is
        /// what served bytes are checked against: the fact's own statement of what its object is,
        /// rather than anything the replicator sends beside the bytes.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// If that field holds no string, so the fact names no object to check against.
        /// </exception>
        private static string DeclaredHashOf(FactGraph graph, Facts.FactReference reference, ContentDeclaration declaration)
        {
            var value = graph.GetFact(reference).GetFieldValue(declaration.HashField);
            if (!(value is Facts.FieldValueString hash))
            {
                throw new InvalidOperationException(
                    $"The {declaration.HashField} field of this {reference.Type} fact holds no content hash, " +
                    "so there is nothing to check the object against.");
            }
            return hash.StringValue;
        }

        /// <summary>
        /// Retrieve results of a specification.
        /// Unlike Watch, results of Query are not updated with new facts.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: it may be absent from the next result once a
        /// witness written elsewhere arrives. See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact">The type of the starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given">The starting point for the query</param>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>The results</returns>
        /// <exception cref="ArgumentNullException">If the given is null</exception>
        /// <exception cref="DistributionDeniedException">If a replicator denied a feed of this
        /// specification for a structural reason. Use <see cref="QueryWithDiagnostics{TFact, TProjection}(Specification{TFact, TProjection}, TFact, CancellationToken)"/>
        /// to read the decisions instead of throwing on them.</exception>
        public async Task<ImmutableList<TProjection>> Query<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            CancellationToken cancellationToken = default) where TFact : class
        {
            var (results, _) = await RunQuery<TFact, TProjection>(specification, given, throwOnStructuralDenial: true, cancellationToken).ConfigureAwait(false);
            return results;
        }

        /// <summary>
        /// Retrieve results of a specification, along with what the replicator decided about
        /// each of its feeds.
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="Query{TFact, TProjection}(Specification{TFact, TProjection}, TFact, CancellationToken)"/>,
        /// this never throws on a decision. A denied feed yields a diagnostic and contributes
        /// no results.
        /// </remarks>
        /// <typeparam name="TFact">The type of the starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given">The starting point for the query</param>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>The results, and one diagnostic per decision the replicator reported</returns>
        /// <exception cref="ArgumentNullException">If the given is null</exception>
        public async Task<(ImmutableList<TProjection> Results, ImmutableList<DistributionDiagnostic> Diagnostics)> QueryWithDiagnostics<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            CancellationToken cancellationToken = default) where TFact : class
        {
            return await RunQuery<TFact, TProjection>(specification, given, throwOnStructuralDenial: false, cancellationToken).ConfigureAwait(false);
        }

        private async Task<(ImmutableList<TProjection> Results, ImmutableList<DistributionDiagnostic> Diagnostics)> RunQuery<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            bool throwOnStructuralDenial,
            CancellationToken cancellationToken) where TFact : class
        {
            if (given == null)
            {
                throw new ArgumentNullException(nameof(given));
            }

            var graph = factManager.Serialize(given);
            var givenReference = graph.Last;
            var givenTuple = FactReferenceTuple.Empty
                .Add(specification.Givens.Single().Label.Name, givenReference);
            return await RunSpecification<TProjection>(specification, graph, givenReference, givenTuple, throwOnStructuralDenial, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Retrieve results of a specification.
        /// Unlike Watch, results of Query are not updated with new facts.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: it may be absent from the next result once a
        /// witness written elsewhere arrives. See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact1">The type of the first starting point</typeparam>
        /// <typeparam name="TFact2">The type of the second starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given1">The first starting point for the query</param>
        /// <param name="given2">The second starting point for the query</param>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>The results</returns>
        /// <exception cref="ArgumentNullException">If either given is null</exception>
        /// <exception cref="DistributionDeniedException">If a replicator denied a feed of this
        /// specification for a structural reason. Use <see cref="QueryWithDiagnostics{TFact1, TFact2, TProjection}(Specification{TFact1, TFact2, TProjection}, TFact1, TFact2, CancellationToken)"/>
        /// to read the decisions instead of throwing on them.</exception>
        public async Task<ImmutableList<TProjection>> Query<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            CancellationToken cancellationToken = default) where TFact1 : class where TFact2 : class
        {
            var (results, _) = await RunQuery<TFact1, TFact2, TProjection>(specification, given1, given2, throwOnStructuralDenial: true, cancellationToken).ConfigureAwait(false);
            return results;
        }

        /// <summary>
        /// Retrieve results of a specification, along with what the replicator decided about
        /// each of its feeds.
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="Query{TFact1, TFact2, TProjection}(Specification{TFact1, TFact2, TProjection}, TFact1, TFact2, CancellationToken)"/>,
        /// this never throws on a decision. A denied feed yields a diagnostic and contributes
        /// no results.
        /// </remarks>
        /// <typeparam name="TFact1">The type of the first starting point</typeparam>
        /// <typeparam name="TFact2">The type of the second starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given1">The first starting point for the query</param>
        /// <param name="given2">The second starting point for the query</param>
        /// <param name="cancellationToken">To cancel the operation</param>
        /// <returns>The results, and one diagnostic per decision the replicator reported</returns>
        /// <exception cref="ArgumentNullException">If either given is null</exception>
        public async Task<(ImmutableList<TProjection> Results, ImmutableList<DistributionDiagnostic> Diagnostics)> QueryWithDiagnostics<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            CancellationToken cancellationToken = default) where TFact1 : class where TFact2 : class
        {
            return await RunQuery<TFact1, TFact2, TProjection>(specification, given1, given2, throwOnStructuralDenial: false, cancellationToken).ConfigureAwait(false);
        }

        private async Task<(ImmutableList<TProjection> Results, ImmutableList<DistributionDiagnostic> Diagnostics)> RunQuery<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            bool throwOnStructuralDenial,
            CancellationToken cancellationToken) where TFact1 : class where TFact2 : class
        {
            if (given1 == null)
            {
                throw new ArgumentNullException(nameof(given1));
            }
            if (given2 == null)
            {
                throw new ArgumentNullException(nameof(given2));
            }

            var graph1 = factManager.Serialize(given1);
            var givenReference1 = graph1.Last;
            var graph2 = factManager.Serialize(given2);
            var givenReference2 = graph2.Last;
            var givenTuple = FactReferenceTuple.Empty
                .Add(specification.Givens[0].Label.Name, givenReference1)
                .Add(specification.Givens[1].Label.Name, givenReference2);
            return await RunSpecification<TProjection>(specification, graph1.AddGraph(graph2), givenReference1, givenTuple, throwOnStructuralDenial, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Observe the results of a specification, including changes.
        /// Unlike Query, results of Watch are updated with new facts.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact">The type of the starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given">The starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Watch<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            Action<TProjection> added)
            where TFact : class
        {
            return Watch<TFact, TProjection>(specification, given,
                projection =>
                {
                    added(projection);
                    Func<Task> result = () => Task.CompletedTask;
                    return Task.FromResult(result);
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes.
        /// Unlike Query, results of Watch are updated with new facts.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact">The type of the starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given">The starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Watch<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            Func<TProjection, Action> added)
            where TFact : class
        {
            return Watch<TFact, TProjection>(specification, given,
                projection =>
                {
                    var removed = added(projection);
                    Func<Task> result = () =>
                    {
                        removed();
                        return Task.CompletedTask;
                    };
                    return Task.FromResult(result);
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes.
        /// Unlike Query, results of Watch are updated with new facts.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact">The type of the starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given">The starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Watch<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            Func<TProjection, Task> added)
            where TFact : class
        {
            return Watch<TFact, TProjection>(specification, given,
                async projection =>
                {
                    await added(projection).ConfigureAwait(false);
                    return () => Task.CompletedTask;
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes.
        /// Unlike Query, results of Watch are updated with new facts.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact">The type of the starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given">The starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Watch<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            Func<TProjection, Task<Func<Task>>> added)
            where TFact : class
        {
            if (given == null)
            {
                throw new ArgumentNullException(nameof(given));
            }

            var graph = factManager.Serialize(given);
            var givenReference = graph.Last;
            var givenTuple = FactReferenceTuple.Empty
                .Add(specification.Givens.Single().Label.Name, givenReference);
            Func<object, Task<Func<Task>>> onAdded = (object obj) => added((TProjection)obj);
            var observer = factManager.StartObserver(givenTuple, specification, onAdded, keepAlive: false);
            return observer;
        }

        /// <summary>
        /// Observe the results of a specification, including changes.
        /// Unlike Query, results of Watch are updated with new facts.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact1">The type of the first starting point</typeparam>
        /// <typeparam name="TFact2">The type of the second starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given1">The first starting point for the query</param>
        /// <param name="given2">The second starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Watch<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            Action<TProjection> added)
            where TFact1 : class
            where TFact2 : class
        {
            return Watch<TFact1, TFact2, TProjection>(specification, given1, given2,
                projection =>
                {
                    added(projection);
                    Func<Task> result = () => Task.CompletedTask;
                    return Task.FromResult(result);
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes.
        /// Unlike Query, results of Watch are updated with new facts.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact1">The type of the first starting point</typeparam>
        /// <typeparam name="TFact2">The type of the second starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given1">The first starting point for the query</param>
        /// <param name="given2">The second starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Watch<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            Func<TProjection, Action> added)
            where TFact1 : class
            where TFact2 : class
        {
            return Watch<TFact1, TFact2, TProjection>(specification, given1, given2,
                projection =>
                {
                    var removed = added(projection);
                    Func<Task> result = () =>
                    {
                        removed();
                        return Task.CompletedTask;
                    };
                    return Task.FromResult(result);
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes.
        /// Unlike Query, results of Watch are updated with new facts.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact1">The type of the first starting point</typeparam>
        /// <typeparam name="TFact2">The type of the second starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given1">The first starting point for the query</param>
        /// <param name="given2">The second starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Watch<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            Func<TProjection, Task> added)
            where TFact1 : class
            where TFact2 : class
        {
            return Watch<TFact1, TFact2, TProjection>(specification, given1, given2,
                async projection =>
                {
                    await added(projection).ConfigureAwait(false);
                    return () => Task.CompletedTask;
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes.
        /// Unlike Query, results of Watch are updated with new facts.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact1">The type of the first starting point</typeparam>
        /// <typeparam name="TFact2">The type of the second starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given1">The first starting point for the query</param>
        /// <param name="given2">The second starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Watch<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            Func<TProjection, Task<Func<Task>>> added)
            where TFact1 : class
            where TFact2 : class
        {
            if (given1 == null)
            {
                throw new ArgumentNullException(nameof(given1));
            }

            if (given2 == null)
            {
                throw new ArgumentNullException(nameof(given2));
            }

            var graph1 = factManager.Serialize(given1);
            var givenReference1 = graph1.Last;
            var graph2 = factManager.Serialize(given2);
            var givenReference2 = graph2.Last;
            var givenTuple = FactReferenceTuple.Empty
                .Add(specification.Givens[0].Label.Name, givenReference1)
                .Add(specification.Givens[1].Label.Name, givenReference2);
            Func<object, Task<Func<Task>>> onAdded = (object obj) => added((TProjection)obj);
            var observer = factManager.StartObserver(givenTuple, specification, onAdded, keepAlive: false);
            return observer;
        }

        /// <summary>
        /// Observe the results of a specification, including changes from the remote replicator.
        /// Unlike Watch, results of Subscribe are updated with new facts from the remote replicator.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. The remote replicator is a peer too, so subscribing to it settles no negation.
        /// See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact">The type of the starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given">The starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Subscribe<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            Action<TProjection> added)
            where TFact : class
        {
            return Subscribe<TFact, TProjection>(specification, given,
                projection =>
                {
                    added(projection);
                    Func<Task> result = () => Task.CompletedTask;
                    return Task.FromResult(result);
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes from the remote replicator.
        /// Unlike Watch, results of Subscribe are updated with new facts from the remote replicator.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. The remote replicator is a peer too, so subscribing to it settles no negation.
        /// See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact">The type of the starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given">The starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Subscribe<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            Func<TProjection, Action> added)
            where TFact : class
        {
            return Subscribe<TFact, TProjection>(specification, given,
                projection =>
                {
                    var removed = added(projection);
                    Func<Task> result = () =>
                    {
                        removed();
                        return Task.CompletedTask;
                    };
                    return Task.FromResult(result);
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes from the remote replicator.
        /// Unlike Watch, results of Subscribe are updated with new facts from the remote replicator.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. The remote replicator is a peer too, so subscribing to it settles no negation.
        /// See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact">The type of the starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given">The starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Subscribe<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            Func<TProjection, Task> added)
            where TFact : class
        {
            return Subscribe<TFact, TProjection>(specification, given,
                async projection =>
                {
                    await added(projection).ConfigureAwait(false);
                    return () => Task.CompletedTask;
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes from the remote replicator.
        /// Unlike Watch, results of Subscribe are updated with new facts from the remote replicator.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. The remote replicator is a peer too, so subscribing to it settles no negation.
        /// See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact">The type of the starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given">The starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns>To control the observer</returns>
        public IObserver Subscribe<TFact, TProjection>(
            Specification<TFact, TProjection> specification,
            TFact given,
            Func<TProjection, Task<Func<Task>>> added)
            where TFact : class
        {
            if (given == null)
            {
                throw new ArgumentNullException(nameof(given));
            }

            var graph = factManager.Serialize(given);
            var givenReference = graph.Last;
            var givenTuple = FactReferenceTuple.Empty
                .Add(specification.Givens.Single().Label.Name, givenReference);
            Func<object, Task<Func<Task>>> onAdded = (object obj) => added((TProjection)obj);
            var observer = factManager.StartObserver(givenTuple, specification, onAdded, keepAlive: true);
            return observer;
        }

        /// <summary>
        /// Observe the results of a specification, including changes from the remote replicator.
        /// Unlike Watch, results of Subscribe are updated with new facts from the remote replicator.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. The remote replicator is a peer too, so subscribing to it settles no negation.
        /// See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact1">The type of the first starting point</typeparam>
        /// <typeparam name="TFact2">The type of the second starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given1">The first starting point for the query</param>
        /// <param name="given2">The second starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns></returns>
        public IObserver Subscribe<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            Action<TProjection> added)
            where TFact1 : class
            where TFact2 : class
        {
            return Subscribe<TFact1, TFact2, TProjection>(specification, given1, given2,
                projection =>
                {
                    added(projection);
                    Func<Task> result = () => Task.CompletedTask;
                    return Task.FromResult(result);
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes from the remote replicator.
        /// Unlike Watch, results of Subscribe are updated with new facts from the remote replicator.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. The remote replicator is a peer too, so subscribing to it settles no negation.
        /// See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact1">The type of the first starting point</typeparam>
        /// <typeparam name="TFact2">The type of the second starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given1">The first starting point for the query</param>
        /// <param name="given2">The second starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns></returns>
        public IObserver Subscribe<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            Func<TProjection, Action> added)
            where TFact1 : class
            where TFact2 : class
        {
            return Subscribe<TFact1, TFact2, TProjection>(specification, given1, given2,
                projection =>
                {
                    var removed = added(projection);
                    Func<Task> result = () =>
                    {
                        removed();
                        return Task.CompletedTask;
                    };
                    return Task.FromResult(result);
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes from the remote replicator.
        /// Unlike Watch, results of Subscribe are updated with new facts from the remote replicator.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. The remote replicator is a peer too, so subscribing to it settles no negation.
        /// See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact1">The type of the first starting point</typeparam>
        /// <typeparam name="TFact2">The type of the second starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given1">The first starting point for the query</param>
        /// <param name="given2">The second starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns></returns>
        public IObserver Subscribe<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            Func<TProjection, Task> added)
            where TFact1 : class
            where TFact2 : class
        {
            return Subscribe<TFact1, TFact2, TProjection>(specification, given1, given2,
                async projection =>
                {
                    await added(projection).ConfigureAwait(false);
                    return () => Task.CompletedTask;
                }
            );
        }

        /// <summary>
        /// Observe the results of a specification, including changes from the remote replicator.
        /// Unlike Watch, results of Subscribe are updated with new facts from the remote replicator.
        /// </summary>
        /// <remarks>
        /// A result is exact for this replica's own graph. Replicas are peers, so no replica's answer is authoritative.
        /// A row that rests on a <c>notExists</c> is provisional: its removal function is called when a witness
        /// written elsewhere arrives. The remote replicator is a peer too, so subscribing to it settles no negation.
        /// See <see href="https://github.com/jinaga/jinaga.net#what-a-result-promises">What a Result Promises</see>.
        /// </remarks>
        /// <typeparam name="TFact1">The type of the first starting point</typeparam>
        /// <typeparam name="TFact2">The type of the second starting point</typeparam>
        /// <typeparam name="TProjection">The type of the results</typeparam>
        /// <param name="specification">Defines which facts to match and how to project them</param>
        /// <param name="given1">The first starting point for the query</param>
        /// <param name="given2">The second starting point for the query</param>
        /// <param name="added">Called when a result is added. Optionally return a function to be called when it is removed.</param>
        /// <returns></returns>
        public IObserver Subscribe<TFact1, TFact2, TProjection>(
            Specification<TFact1, TFact2, TProjection> specification,
            TFact1 given1,
            TFact2 given2,
            Func<TProjection, Task<Func<Task>>> added)
            where TFact1 : class
            where TFact2 : class
        {
            if (given1 == null)
            {
                throw new ArgumentNullException(nameof(given1));
            }

            if (given2 == null)
            {
                throw new ArgumentNullException(nameof(given2));
            }

            var graph1 = factManager.Serialize(given1);
            var givenReference1 = graph1.Last;
            var graph2 = factManager.Serialize(given2);
            var givenReference2 = graph2.Last;
            var givenTuple = FactReferenceTuple.Empty
                .Add(specification.Givens[0].Label.Name, givenReference1)
                .Add(specification.Givens[1].Label.Name, givenReference2);
            Func<object, Task<Func<Task>>> onAdded = (object obj) => added((TProjection)obj);
            var observer = factManager.StartObserver(givenTuple, specification, onAdded, keepAlive: true);
            return observer;
        }

        /// <summary>
        /// Remove all facts meeting the purge conditions.
        /// </summary>
        /// <returns>Resolves when finished</returns>
        public async Task Purge()
        {
            await factManager.Purge().ConfigureAwait(false);
        }

        /// <summary>
        /// Wait for any background processes to stop.
        /// </summary>
        /// <returns>Resolved when background processes are finished</returns>
        public async Task Unload()
        {
            try
            {
                logger.LogInformation("Unload starting");

                await factManager.Unload().ConfigureAwait(false);

                logger.LogInformation("Unload succeeded");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unload failed");
                throw;
            }
        }

        /// <summary>
        /// Dispose of resources asynchronously.
        /// </summary>
        /// <returns>A task that represents the asynchronous dispose operation.</returns>
        public async ValueTask DisposeAsync()
        {
            if (!disposed)
            {
                disposed = true;
                await Unload().ConfigureAwait(false);
            }
        }

        private async Task<(ImmutableList<TProjection> Results, ImmutableList<DistributionDiagnostic> Diagnostics)> RunSpecification<TProjection>(
            Specification specification,
            FactGraph graph,
            FactReference givenReference,
            FactReferenceTuple givenTuple,
            bool throwOnStructuralDenial,
            CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();

            try
            {
                logger.LogInformation("Query starting for {Specification}", specification.ToDescriptiveString());

                var givenReferences = ImmutableList.Create(givenReference);
                var graphSpecification = GraphSpecification.From(specification, out _);
                if (graphSpecification != null)
                {
                    var products = graphSpecification.Execute(givenTuple, graph);
                    var productAnchorProjections = factManager.DeserializeProductsFromGraph(
                        graph, specification.Projection, products, typeof(TProjection), "", null);

                    stopwatch.Stop();
                    logger.LogInformation("Query was able to run on graph in {ElapsedMilliseconds} ms", stopwatch.ElapsedMilliseconds);

                    // This specification ran on the graph the caller already held, so no
                    // replicator was asked and there is nothing for it to have decided.
                    return (productAnchorProjections.Select(pap => (TProjection)pap.Projection).ToImmutableList(),
                        ImmutableList<DistributionDiagnostic>.Empty);
                }
                else
                {
                    var diagnostics = ImmutableList.CreateBuilder<DistributionDiagnostic>();
                    var products = await factManager.Query(givenTuple, specification, diagnostics.Add, throwOnStructuralDenial, cancellationToken).ConfigureAwait(false);
                    var productProjections = await factManager.ComputeProjections(specification.Projection, products, typeof(TProjection), null, string.Empty, cancellationToken).ConfigureAwait(false);
                    var projections = productProjections
                        .Select(pair => (TProjection)pair.Projection)
                        .ToImmutableList();

                    stopwatch.Stop();
                    logger.LogInformation("Query succeeded after {ElapsedMilliseconds} ms", stopwatch.ElapsedMilliseconds);

                    return (projections, diagnostics.ToImmutable());
                }
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                logger.LogError(ex, "Query failed after {ElapsedMilliseconds} ms", stopwatch.ElapsedMilliseconds);
                throw;
            }
        }

        /// <summary>
        /// Export all facts from the store to JSON format.
        /// </summary>
        /// <param name="stream">The stream to write the JSON data to</param>
        public async Task ExportFactsToJson(Stream stream)
        {
            await Internal.ExportFactsToJson(stream);
        }

        /// <summary>
        /// Export all facts from the store to Factual format.
        /// </summary>
        /// <param name="stream">The stream to write the Factual data to</param>
        public async Task ExportFactsToFactual(Stream stream)
        {
            await Internal.ExportFactsToFactual(stream);
        }
    }
}
