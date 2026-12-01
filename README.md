# Hive Utilities Library

Hive Utilities Library is a C# utility library targeting .NET 10. Its current focus is byte and text streams, serialization, filesystem entries, and utilities for coordinating stream operations.

## Features

- Stream contracts for input, output, duplex, and seekable streams in `hive.io.core`.[^junie-streams]
- In-memory `ByteStream` and `StringStream` implementations with optional parent streams.[^junie-streams]
- `DataStream` for primitive and string serialization, with `DataStreamReadable` and `DataStreamWritable` contracts for custom types.
- `ObjectStream` for length-prefixed object serialization using CBOR by default or a selected engine.[^junie-serialization]
- Cryptographic engines for AES-GCM, ChaCha20-Poly1305, legacy Blowfish, and sequential encryption pipelines.[^junie-crypto]
- `PrintStream` for encoded text input and output; UTF-8 is the default encoding.
- `Entry`, `FileStream`, and snapshot-based `DirectoryStream` APIs in `hive.io.filesystem` and `hive.io`.[^junie-filesystem]
- Optional input, output, and duplex buffer wrappers.
- FIFO sequential execution utilities in `hive.execution`.[^junie-streams]
- Conversion helpers and text constants in `hive.data`.[^junie-serialization]

## Requirements

- .NET 10 SDK

## Build

Build the solution from the repository root:

```shell
dotnet build hive-utilities-library.slnx
```

The library project can also be built on its own:

```shell
dotnet build hive/hive.csproj
```

To reference the library from another project, add a project reference to `hive/hive.csproj`:

```xml
<ItemGroup>
  <ProjectReference Include="../hive/hive.csproj" />
</ItemGroup>
```

## Quick start

`ByteStream` stores its written bytes locally and supports both input and output. `DataStream` adds typed serialization on top, so the same in-memory stream can be written to and read from:

```csharp
using System;
using hive.io;

using ByteStream memory = new();
DataStream data = memory.asDataStream();

data.writeString("Hello, streams!");
Console.WriteLine(data.readString());
```

## Stream notes

- `DataStream` provides typed read/write helpers for supported primitive values, `DateTime`, and strings. Custom types can implement `DataStreamWritable`, `DataStreamReadable`, or both through `DataStreamReadableWritable`.
- `PrintStream.print()` writes text without a line ending; `printIn()` appends the platform newline. Both use the stream's default encoding unless one is supplied.
- `EntryAccessMode.Default` is `Open | Create | Read`; it creates a missing file or truncates an existing file as soon as it is opened, and permits both reading and writing. `new FileStream(...)` and `.asFileStream()` use the same default. `CreateNew` can be combined with `Open` to defer truncation until the first non-empty write, while `Append`, `AppendWithNewline`, `AppendWithPriorNewline`, and `AppendPositionReset` provide distinct non-truncating write positions.
- `Entry.listChildren()`, `listFiles()`, and `listDirectories()` enumerate immediate children and accept optional predicates to filter the returned entries.
- `DirectoryStream` exposes a snapshot of a directory's immediate child paths; it does not stream the contents of those files or track later directory changes.
- The buffer stream types add their own read-ahead and/or write buffering around an existing stream. They are opt-in wrappers; buffer behavior otherwise depends on the concrete stream implementation.
- Built-in stream implementations and wrappers serialize operations through shared sequential queues, so an operation waits for earlier work on the associated streams.

## Object serialization

`ObjectStream` writes each serialized object as a length-prefixed byte payload. Its no-engine overloads use CBOR; an `Engine<byte[]>` can be passed directly because its native representation already matches the stream. For example, with an application-defined type implementing `Serialisable<T>` and `Deserialisable<T>`:

```csharp
using hive.io;
using hive.io.conversion;

using ByteStream memory = new();
ObjectStream objects = memory.asObjectStream(maximumObjectSize: 1_048_576);

objects.writeObject(value); // CBOR by default
objects.flush();
MyType restored = objects.readObject<MyType>();
```

`ByteArrayCapableEngine<T>` and `StringCapableEngine<T>` extend `Engine<T>` with explicit byte-array and string serialization mappings. `ObjectStream` is non-generic because it frames byte arrays; choose a compatible engine per `writeObject`/`readObject` call, or supply `defaultEngine` to its constructor or `asObjectStream()` for calls without an explicit engine. It supports native `byte[]` engines, `ByteArrayCapableEngine<T>`, serialized data types implementing `ConvertibleTo<byte[]>` or `ConvertibleFrom<byte[]>`, and string-capable engines. Without a custom engine, it defaults to CBOR. The shortcut also accepts optional encoding and maximum-payload-size arguments. `CborEngine` implements the byte-array mapping by delegating to its native byte-array methods.

## Cryptography

`AesCryptographicEngine` uses AES-GCM and `ChaCha20Poly1305CryptographicEngine` uses ChaCha20-Poly1305; both generate a fresh nonce and authentication tag per payload. `BlowfishCryptographicEngine` is deprecated and retained for compatibility/testing; it uses CBC with an HMAC-SHA-256 authentication tag. `SequentialCryptographicEngine` encrypts in the listed order and decrypts in reverse, including nested pipelines. `TitanCryptographicEngine` applies AES-GCM, then ChaCha20-Poly1305, then AES-GCM, with independent keys derived for each stage. Cryptographic engines can also be supplied to `ObjectStream`, where objects are encoded as CBOR before encryption. Supply securely generated key material and protect it appropriately. Combining authenticated ciphers adds overhead and does not replace sound key management; AES-GCM alone is generally sufficient for new applications.

## Sandbox

The `sandbox` project is a small executable used for manual experimentation. Run it with:

```shell
dotnet run --project sandbox/sandbox.csproj
```

The current sandbox program opens `test.txt` through `.asFileStream()` with the default access mode. A missing file is created; an existing file is truncated when opened, so repeated runs replace its contents rather than append.

## Development acknowledgement

JetBrains Junie was used during development of this software; the footnotes above briefly identify the areas where it assisted.

## License

This project is distributed under the Mozilla Public License 2.0. See [LICENSE](LICENSE) for the full text.

[^junie-streams]: Junie assisted with stream APIs and their checks.
[^junie-serialization]: Junie assisted with serialization and conversion APIs.
[^junie-filesystem]: Junie assisted with filesystem entry APIs.
[^junie-crypto]: Junie assisted with cryptographic engine APIs and checks.
