# Photo Album

A console application that stores and reads images through a Jinaga replicator, under authorization and distribution rules.

An image is too large to be a fact.
A `Photo` fact names the image by its content hash, and the application uploads the bytes separately.
The replicator uses the rules for the fact to decide who may upload the image and who may read it.

## Run it

You need Docker and the .NET 10 SDK.
Run these commands from this folder:

```bash
docker compose up -d --wait
dotnet run
```

If port 8080 is taken, set `PHOTO_ALBUM_PORT` to another port for both commands:

```bash
export PHOTO_ALBUM_PORT=8090
```

When you are done, remove the replicator and everything it stored:

```bash
docker compose down -v
```

## What you see

```
Using the replicator at http://localhost:8080/jinaga
Logged in as two users: member and outsider.
The member saved an album and a photo.

Member uploads the image:   stored 1737 bytes
Member reads the image:     1737 bytes of image/png, hash verified
Outsider reads the image:   ContentRefusedException, code forbidden
Outsider uploads the image: ContentRefusedException, code forbidden
```

- **Member uploads the image.**
  The authorization rules let a member of the album create the photo, so the replicator accepts the image that the photo names.
- **Member reads the image.**
  The member sends the specification "photos of this album" as proof.
  The distribution rules share that specification with the album's members, and its results include this photo.
  The client hashes the bytes as it reads them, and throws if they do not match the photo's hash.
- **Outsider reads the image.**
  The outsider sends the same proof, but the rules do not share it with them.
- **Outsider uploads the image.**
  The outsider could not have created the photo, so they may not upload its image either.

## If the replicator does not start

`docker compose up --wait` reports `unhealthy` when the replicator cannot load its policy.
Check this first if something goes wrong:

```bash
docker compose logs replicator
```

`Error loading rule set from /var/lib/replicator/policies/photo-album.policy` means that the replicator does not accept the policy that Jinaga.NET wrote.
The rest of the message says which part it refused.

## The files

| File | What it holds |
|---|---|
| `Model.cs` | The facts, and the specification for the photos of an album |
| `JinagaConfig.cs` | Who may create each fact, who may see photos, and which facts carry an image |
| `Program.cs` | The steps above |
| `DemoAuthentication.cs` | Login for the two demo users |
| `policies/photo-album.policy` | The rules as the replicator reads them, generated from `JinagaConfig.cs` |
| `authentication/demo.provider` | The key that the replicator checks logins with |

## Change the rules

The replicator reads the generated policy, not `JinagaConfig.cs`.
After you change the rules, generate the policy again and restart the replicator:

```bash
dotnet tool restore
dotnet build
dotnet jinaga print policy bin/Debug/net10.0/PhotoAlbum.dll > policies/photo-album.policy
docker compose up -d --wait --force-recreate
```

If the `print` command fails, it writes its error into the policy file, so look at the file before you restart.

## Logging in, for this demo only

The application signs its own tokens with the key in `authentication/demo.provider`.
That key is published in this repository, so anybody can log in as anybody.
For that reason, `docker-compose.yml` accepts connections from your machine only.
In a real application, users log in with an identity provider, and the replicator is configured with that provider's public key.
See [Authentication](https://github.com/jinaga/jinaga-replicator#authentication) in the replicator's documentation.
