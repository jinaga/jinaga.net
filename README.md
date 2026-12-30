# Jinaga.NET

Resilient, reliable data transfer for .NET.

## What it Does

In [Jinaga](https://jinaga.com), you define a data model in terms of immutable facts.
A fact represents an entity, a change to an entity, or a decision that a user or service has made.

In Jinaga.NET, facts are C# `record`s.:

```C#
[FactType("Corporate.Company")]
record Company(string identifier) {}

[FactType("Corporate.Employee")]
record Employee(Company company, int employeeNumber) {}
```

When a user or service makes a decision, you will add a fact to the system.
This will store it in the local database.
It will also update the local UI.
And it will publish it so that others can learn about the decision.

```C#
var contoso = await j.Fact(new Company("Contoso"));
var jane = await j.Fact(new Employee(contoso, 1));
var bob = await j.Fact(new Employee(contoso, 2));
```

To query facts, write a specification.
Start at a know fact and find all related facts that match that specification.

```C#
var employeesOfCompany = Given<Company>.Match((company, facts) =>
    from employee in facts.OfType<Employee>()
    where employee.company == company
    select employee
);

var contosoEmployees = await j.Query(contoso, employeesOfCompany);
```

A query returns results at a point in time.
If you want to keep a user interface up-to-date, you will need to set up an event-based watch.

```C#
var observer = j.Watch(contoso, employeesOfCompany, employee =>
{
    var component = AddEmployeeComponent(employee);
    return () =>
    {
        RemoveEmployeeComponent(component);
    };
});
```

Finally, if you want to be notified in real time of new information, just change `Watch` to `Subscribe`.

```C#
var subscription = j.Subscribe(contoso, employeesOfCompany, employee =>
{
    var component = AddEmployeeComponent(employee);
    return () =>
    {
        RemoveEmployeeComponent(component);
    };
});
```

The client will open a persistent connection with the server.
The server will notify the client the moment a new employee is hired.
Because the client already set up a watch, the new employee will appear on the UI.

## What a Result Promises

`Query`, `Watch`, and `Subscribe` all answer from the graph of facts that this replica holds.
Knowing what that answer promises, and what it does not, is what keeps a consumer from acting on information that has not settled.

- **A result is exact for this replica's own graph.**
  That graph is always a consistent state.
  A fact is never stored before its predecessors, a store saves each batch of facts together, and a read sees one snapshot, so no result is computed over half of a change.
- **Replicas are peers.**
  There is no global order and no authoritative answer.
  A result can differ from another replica's until the same facts have reached both, and then the two agree.
  A replicator is a peer with a graph of its own, so comparing a local watch against a query of the replicator compares two replicas.
  It does not check one of them against the truth.
- **A negation is provisional.**
  A `notExists` condition is evaluated over the local graph.
  A row whose negative condition holds here may leave the result when a witness written elsewhere arrives.
  `Watch` and `Subscribe` then call that row's removal function, and `Query`, run again, omits the row.

### Record the Premise

For an action that must not run on a provisional negation, record the premise in the model.
The fact that the handler writes names the facts it acted on.
A concurrent contradiction is then visible in history, and a specification can find it.

Suppose a facility manager assigns an office to each employee who has not been terminated.

```C#
[FactType("Corporate.Facility")]
record Facility(User manager, Company company, string name) {}

[FactType("Corporate.Termination")]
record Termination(Employee employee) {}

[FactType("Corporate.OfficeAssignment")]
record OfficeAssignment(Facility facility, Employee employee, string roomNumber) {}
```

The decision reads a negation, so it is provisional.

```C#
var employeesToAssign = Given<Company>.Match((company, facts) =>
    from employee in facts.OfType<Employee>()
    where employee.company == company
    where !facts.Any<Termination>(termination => termination.employee == employee)
    select employee
);
```

The assignment names the employee that the decision acted on.
That reference is the premise.

```C#
var assignment = await j.Fact(new OfficeAssignment(facility, employee, "101"));
```

A `Termination` written on another replica does not erase that assignment, and it does not need to.
Both facts are in history, so a specification finds the pairs that contradict one another.

```C#
var contradictedAssignments = Given<Facility>.Match((facility, facts) =>
    from assignment in facts.OfType<OfficeAssignment>()
    where assignment.facility == facility
    from termination in facts.OfType<Termination>()
    where termination.employee == assignment.employee
    select assignment
);
```

A watch on that specification tells the facility manager which assignments to revisit.
Without the premise, the contradiction would show up only as a row that quietly left a result.

To narrow who can make a decision, name that principal with an authorization rule.
Only the facility's manager can write an assignment for that facility.
That does not make the decision unique: the same manager on two devices can still write competing assignments.
It leaves one principal, who can see each conflict in history and resolve it.

```C#
private static AuthorizationRules Authorization(AuthorizationRules r) => r
    .Any<User>()
    .Type<OfficeAssignment>(assignment => assignment.facility.manager)
    ;
```

### When the Replicator Refuses a Feed

A replicator's distribution rules decide which feeds of a specification a user may read, and it reports a decision for each feed.
`JinagaClient` reads those decisions, so a refusal is not mistaken for a result with no facts.

- **A structural denial throws.**
  When no distribution rule matches the specification (`NoMatchingRule`), or the specification is narrower than the rule allows (`SpecMoreRestrictiveThanRule`), no later fact can change the answer.
  `Query` throws `DistributionDeniedException`, whose `Diagnostics` name each refused feed and the replicator's reason.
  Before 1.2.0, `Query` returned an empty list here. It now throws, so a specification that the rules can't serve fails where it is called.
- **Other decisions do not throw.**
  A `PrincipalExcluded` or `NotAuthenticated` denial, or a `Reactive` decision, can change when a user logs in or a fact arrives.
  `Query` returns what the replica holds.
  When only some feeds of a specification are refused, that result can include rows the replicator excludes, or omit rows it restores, until those feeds are allowed.
  The client asks the replicator again on the next call instead of reusing the earlier answer.
- **Every decision is observable.**
  `OnDistributionDiagnostic` is raised for each decision from `Query`, `Watch` and `Subscribe`.
  `QueryWithDiagnostics` returns the results with the diagnostics, and never throws on a decision.
  `Watch` and `Subscribe` never throw on a decision, because a feed that is refused now may be allowed later.

```C#
var (flights, diagnostics) = await j.QueryWithDiagnostics(flightsOfDay, airlineDay);
foreach (var diagnostic in diagnostics.Where(d => d.IsStructural))
{
    logger.LogError("{Feed} was refused: {Reason}", diagnostic.Feed, diagnostic.Reason);
}
```

### What a Purge Condition Checks

A client configured with `PurgeConditions` deletes a purge root's descendants once the condition's trigger arrives.
To keep a specification from reading what a purge may take, the client checks every `Query`, `Watch` and `Subscribe` before it runs.
A specification the check refuses throws `InvalidOperationException`, naming the purge condition that the specification lacks.

Suppose a contact is purged once it has been deleted, and a tag joins a contact to a label.

```C#
[FactType("Contacts.Contact")]
record Contact(User owner, string identifier) {}

[FactType("Contacts.Deleted")]
record Deleted(Contact contact) {}

[FactType("Contacts.Label")]
record Label(User owner, string name) {}

[FactType("Contacts.Tag")]
record Tag(Contact contact, Label label, string value) {}
```

```C#
var j = JinagaClient.Create(options =>
{
    options.PurgeConditions = p => p
        .Purge<Contact>().WhenExists<Deleted>(deleted => deleted.contact);
});
```

- **The check sees the types that the specification names.**
  A specification names a type where that type is a match's unknown, or where it lies along a path condition.
  It reads both at every depth, including inside existential conditions and collection projections.
  A specification that matches `Contact`, or walks a path through it, is refused unless it carries the purge condition itself.
- **It does not see a fact reached through a predecessor role that the specification never walks.**
  `Tag` has a `contact` role and a `label` role, so every `Tag` descends from a `Contact`.
  A specification that reaches `Tag` from `Label` never names `Contact`, so nothing in it tells the check that a purge applies.
  Recognizing that would take the model's type graph, which the check is never given: it reads the specification and the purge conditions alone.

```C#
var tagsOfLabel = Given<Label>.Match(label =>
    label.Successors().OfType<Tag>(tag => tag.label)
        .Select(tag => tag.value)
);
```

That specification passes the check, and returns the `value` of each `Tag` that carries the label.
Save a `Deleted` for a tagged contact, and the purge removes that contact's `Tag`s with it.

- **A purge changes what an accepted specification returns.**
  `Query`, run again, omits the purged fact.
  `Watch` and `Subscribe` are not told, because a purge runs after the observers are notified and sends no notification of its own.
  A watch that was set up before the purge goes on showing a row that the store no longer holds.

The check guards against a specification that reads a purge root the specification itself names.
It is not a promise that a purge leaves an accepted specification's results unchanged.

## Storing an Object with a Fact

Some facts are about a file, such as a photo.
The fact stays small: it names the object by its content hash.
The object's bytes are uploaded to the replicator separately, and read back by proving that you may see the fact.

```C#
[FactType("Photos.Album")]
record Album(User creator, string name) {}

[FactType("Photos.Photo")]
record Photo(Album album, string contentHash, string mediaType) {}
```

### Declare the Content-Bearing Types

Declare each type that carries an object, with the field holding its hash and the largest object allowed in bytes.
State the media type in one of four ways, one overload each:

| Declaration | The object's media type | Which facts are admitted |
|---|---|---|
| `.Type<Blob>(blob => blob.contentHash, 1024)` | `application/octet-stream` | any |
| `.Type<Report>(report => report.contentHash, 1048576, "application/pdf")` | that constant | any |
| `.Type<Attachment>(attachment => attachment.contentHash, 52428800, attachment => attachment.mediaType)` | the fact's field | any whose field holds a well-formed media type |
| `.Type<Photo>(photo => photo.contentHash, 10485760, photo => photo.mediaType, "image/jpeg", "image/png")` | the fact's field | those whose field holds one of the listed types |

Declare them once, in `JinagaConfig`, and give the same builder to the client:

```C#
public static class JinagaConfig
{
    public static string Content() => ContentRules.Describe(Content);

    public static ContentRules Content(ContentRules r) => r
        .Type<Photo>(
            photo => photo.contentHash,
            10485760,
            photo => photo.mediaType,
            "image/jpeg", "image/png");
}
```

```C#
var j = JinagaClient.Create(options =>
{
    options.HttpEndpoint = new Uri("http://localhost:8080/jinaga");
    options.Content = JinagaConfig.Content;
});
```

`Jinaga.Tool` reads `JinagaConfig.Content`.
`print content` prints the content section of the policy, and `print policy` and `deploy policy` add it after the purge section.
A media type must be a plain `type/subtype`, such as `image/jpeg`: a wildcard or a parameter throws `ArgumentException` where the declaration is built, because the replicator would refuse the policy.
So does listing the same media type twice.
The list overload takes two media types and any number after them, so a list of one, which the constant form states better, and an empty list, which admits nothing, do not compile.

### Upload an Object

Compute the hash with `ContentHash.ComputeAsync`, save the fact, then upload the bytes.
`ContentHash`, `ContentResult` and `ContentHashMismatchException` are in `Jinaga.Content`, and `ContentRefusedException` is in `Jinaga.Http`.

```C#
using var file = File.OpenRead(path);
var hash = await ContentHash.ComputeAsync(file);
var photo = await j.Fact(new Photo(album, hash, "image/jpeg"));

file.Position = 0;
await j.UploadContent(photo, file);
```

`UploadContent` sends any facts still queued first, so the replicator has the fact before it gets the object.
It streams the bytes rather than buffering them.
If the stream can seek, it is rewound and sent again when a request has to be retried.

You own the stream and dispose it, as the `using` above does.
`UploadContent` leaves it open, whether the replicator stored the object or refused it, so you can rewind it and read it again.

### Read an Object

To read an object, pass a specification that leads from a fact you hold to the fact that names the object.
The replicator serves the object only if its distribution rules share that specification with you.

```C#
var photosInAlbum = Given<Album>.Match((album, facts) =>
    from photo in facts.OfType<Photo>()
    where photo.album == album
    select photo
);

var result = await j.ReadContent(photosInAlbum, album, photo);
using (var content = result.Content)
using (var output = File.Create(target))
{
    await content.CopyToAsync(output);
}
```

`result.MediaType` is the media type the replicator served the object as.
`result.Content` streams the bytes as they arrive and hashes them as you read.
If the bytes do not match the hash the fact names, the read that reaches the end throws `ContentHashMismatchException`.
If you stop reading before the end, nothing has been checked.
Dispose the stream when you are done, because it holds the response open.
For a specification with two givens, use the overload that takes both.

### When Content Is Refused

- **An undeclared type fails before anything is sent.**
  `UploadContent` and `ReadContent` throw `InvalidOperationException` for a fact whose type is not in `options.Content`.
- **The replicator's refusal throws `ContentRefusedException`.**
  Its `Code` is the code the replicator sent.
  When reading, a specification the distribution rules do not share with you is `forbidden`, whether or not the object has been uploaded, so that refusal does not reveal whether the object exists.
  If the rules do share it, an object that has not been uploaded yet is `not_uploaded`, and you can try again later.

## Running a Replicator

A Jinaga front end connects to a device called a Replicator.
The Jinaga Replicator is a single machine in a network.
It stores and shares facts.
To get started, create a Replicator of your very own using [Docker](https://www.docker.com/products/docker-desktop/).

```
docker pull jinaga/jinaga-replicator
docker create --name my-replicator -p8080:8080 jinaga/jinaga-replicator
docker start my-replicator
```

This creates and starts a new container called `my-replicator`.
The container is listening at port 8080 for commands.
Configure Jinaga to use the replicator:

```C#
var j = JinagaClient.Create(options =>
{
    options.HttpEndpoint = new Uri("http://localhost:8080/jinaga");
});
```

## Roadmap

[Jinaga.NET](https://github.com/jinaga/jinaga.net) is co-evolving with [Jinaga.JS](https://github.com/jinaga/jinaga.js).
Each of these projects has a front end and a back end.
Either front end is intended to work with either back end.
And the back ends are intended to interconnect to form a decision substrate.

![Jinaga Roadmap](./Documentation/JinagaRoadmap.svg)

### Storage

Jiaga.NET currently has support for SQLite and memory storage.
The next storage solution to implement is PostgreSQL to support Docker deployment.
After that, the MS SQL Server implementation will support enterprise solutions that need to keep the journal transactionally consistent with the projection.

## Release

Each package is versioned separately, by the `<VersionPrefix>` in its `.csproj`.
The `Release` workflow sets those versions, so do not edit one by hand.
It also creates the `YYYYMMDD.N` tag and the GitHub release, and publishes the changed packages to [NuGet](https://www.nuget.org/packages/Jinaga/).
Do not create the tag or the release yourself: that publishes nothing, and the next release would skip every change made before the tag.

Print the plan first.
A dry run is the default, and writes nothing.

```bash
gh workflow run release.yml --ref main
```

Then cut the release.

```bash
gh workflow run release.yml --ref main -f dry-run=false
```

A changed package releases as a patch unless a rule raises it.
To ask for a higher level, add `-f levels="Jinaga=minor"` to both commands.
See [Versioning](Building.md#versioning) and [Releasing to NuGet](Building.md#releasing-to-nuget) for the rules.
