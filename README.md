# Hive Utilities Library

Hive Utilities Library is a C# utility library targeting .NET 10. Its current focus is byte and text streams, serialization, filesystem entries, and utilities for coordinating stream operations.

## Features

- Stream contracts for input, output, duplex, and seekable streams in `hive.io.core`.
- In-memory `ByteStream` and `StringStream` implementations with optional parent streams.
- `DataStream` for primitive and string serialization, with `DataStreamReadable` and `DataStreamWritable` contracts for custom types.
- `PrintStream` for encoded text input and output; UTF-8 is the default encoding.
- `Entry`, `FileStream`, and snapshot-based `DirectoryStream` APIs in `hive.io.filesystem` and `hive.io`.
- Optional input, output, and duplex buffer wrappers.
- FIFO sequential execution utilities in `hive.execution`.
- Conversion helpers and text constants in `hive.data`.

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
- `FileAccessMode.Default` opens an existing file or creates it if missing, with read and write access. `Append` writes at the end; `AppendWithNewline` additionally prefixes the first non-empty write with a newline when the file is non-empty.
- `DirectoryStream` exposes a snapshot of a directory's immediate child paths; it does not stream the contents of those files or track later directory changes.
- The buffer stream types add their own read-ahead and/or write buffering around an existing stream. They are opt-in wrappers; buffer behavior otherwise depends on the concrete stream implementation.
- Built-in stream implementations and wrappers serialize operations through shared sequential queues, so an operation waits for earlier work on the associated streams.

## Sandbox

The `sandbox` project is a small executable used for manual experimentation. Run it with:

```shell
dotnet run --project sandbox/sandbox.csproj
```

The current sandbox program writes to `test.txt` using append mode, so repeated runs add more data to that file.

## License

This project is distributed under the Mozilla Public License 2.0. See [LICENSE](LICENSE) for the full text.
