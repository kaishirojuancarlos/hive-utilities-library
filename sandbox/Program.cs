using hive.io;
using hive.io.conversion;
using hive.io.filesystem;
using FileStream = hive.io.FileStream;

Entry fileEntry = new Entry("test.txt");
FileStream fileStream = fileEntry.asFileStream();
ObjectStream objectStream = new ObjectStream(fileStream);
Abc abc = new Abc();

using ByteStream cborBytes = new();
ObjectStream cborObjects = cborBytes.asObjectStream(maximumObjectSize: 1024);
cborObjects.writeObject(abc);
cborObjects.flush();
if(cborObjects.readObject<Abc>().a != abc.a)
	throw new InvalidOperationException("The default CBOR object-stream shortcut failed its round trip.");
cborObjects.close();

using ByteStream jsonBytes = new();
ObjectStream jsonObjects = jsonBytes.asObjectStream(
	encoding: System.Text.Encoding.Unicode,
	maximumObjectSize: 1024);
JsonEngine jsonEngine = new();
jsonObjects.writeObject(abc, jsonEngine);
jsonObjects.flush();
if(jsonObjects.readObject<Abc, string>(jsonEngine).b != abc.b)
	throw new InvalidOperationException("The string-capable engine object-stream round trip failed.");
jsonObjects.close();

using ByteStream defaultJsonBytes = new();
ObjectStream defaultJsonObjects = defaultJsonBytes.asObjectStream(
	encoding: System.Text.Encoding.Unicode,
	maximumObjectSize: 1024,
	defaultEngine: new JsonEngine());
defaultJsonObjects.writeObject(abc);
defaultJsonObjects.flush();
if(defaultJsonObjects.readObject<Abc>().a != abc.a)
	throw new InvalidOperationException("The configured default engine on asObjectStream failed its round trip.");
defaultJsonObjects.close();

using ByteStream constructorDefaultBytes = new();
ObjectStream constructorDefaultObjects = new(
	constructorDefaultBytes,
	encoding: System.Text.Encoding.Unicode,
	maximumObjectSize: 1024,
	defaultEngine: new JsonEngine());
constructorDefaultObjects.writeObject(abc);
constructorDefaultObjects.flush();
if(constructorDefaultObjects.readObject<Abc>().b != abc.b)
	throw new InvalidOperationException("The configured default engine on the ObjectStream constructor failed its round trip.");
constructorDefaultObjects.close();

objectStream.writeObject(abc);
objectStream.flush();
objectStream.close();

runEntryAccessChecks();

static void runEntryAccessChecks()
{
	string testDirectory = System.IO.Path.Combine(AppContext.BaseDirectory, $"entry-access-tests-{Guid.NewGuid():N}");
	System.IO.Directory.CreateDirectory(testDirectory);
	try
	{
		string defaultPath = System.IO.Path.Combine(testDirectory, "default.txt");
		System.IO.File.WriteAllText(defaultPath, "existing data");
		using(FileStream stream = new(defaultPath))
		{
			if(new System.IO.FileInfo(defaultPath).Length != 0)
				throw new InvalidOperationException("The default file access mode did not truncate the existing file on open.");
			byte[] replacement = System.Text.Encoding.UTF8.GetBytes("replacement");
			stream.write(replacement, 0, replacement.Length);
		}
		assertFileContents(defaultPath, "replacement");

		string entryShortcutPath = System.IO.Path.Combine(testDirectory, "entry-shortcut.txt");
		System.IO.File.WriteAllText(entryShortcutPath, "existing data");
		using(FileStream stream = new Entry(entryShortcutPath).asFileStream())
		{
			if(new System.IO.FileInfo(entryShortcutPath).Length != 0)
				throw new InvalidOperationException("The asFileStream entry shortcut did not truncate the existing file on open.");
			byte[] replacement = System.Text.Encoding.UTF8.GetBytes("entry shortcut");
			stream.write(replacement, 0, replacement.Length);
		}
		assertFileContents(entryShortcutPath, "entry shortcut");

		string pathShortcutPath = System.IO.Path.Combine(testDirectory, "path-shortcut.txt");
		using(FileStream stream = pathShortcutPath.asFileStream())
		{
			byte[] created = System.Text.Encoding.UTF8.GetBytes("path shortcut");
			stream.write(created, 0, created.Length);
		}
		assertFileContents(pathShortcutPath, "path shortcut");

		string createNewPath = System.IO.Path.Combine(testDirectory, "create-new.txt");
		System.IO.File.WriteAllText(createNewPath, "abcdef");
		using(FileStream stream = new(createNewPath, EntryAccessMode.Open | EntryAccessMode.CreateNew | EntryAccessMode.Read))
		{
			byte[] original = new byte[3];
			if(stream.read(original, 0, original.Length) != original.Length || System.Text.Encoding.UTF8.GetString(original) != "abc")
				throw new InvalidOperationException("Open | CreateNew did not preserve existing data before the first write.");
			byte[] replacement = System.Text.Encoding.UTF8.GetBytes("xy");
			stream.write(replacement, 0, replacement.Length);
		}
		assertFileContents(createNewPath, "xy");

		bool createNewRejectedExistingFile = false;
		try
		{
			using FileStream _ = new(createNewPath, EntryAccessMode.CreateNew | EntryAccessMode.Read);
		}
		catch(IOException)
		{
			createNewRejectedExistingFile = true;
		}
		if(!createNewRejectedExistingFile)
			throw new InvalidOperationException("CreateNew opened an existing file without Open.");

		string appendPath = System.IO.Path.Combine(testDirectory, "append.txt");
		System.IO.File.WriteAllText(appendPath, "abc");
		using(FileStream stream = new(appendPath, EntryAccessMode.Open | EntryAccessMode.Append | EntryAccessMode.Read))
		{
			byte[] appended = System.Text.Encoding.UTF8.GetBytes("cd");
			stream.write(appended, 0, appended.Length);
		}
		assertFileContents(appendPath, "abccd");

		string newlinePath = System.IO.Path.Combine(testDirectory, "append-newline.txt");
		System.IO.File.WriteAllText(newlinePath, "abc");
		using(FileStream stream = new(newlinePath, EntryAccessMode.Open | EntryAccessMode.AppendWithNewline | EntryAccessMode.Read))
		{
			byte[] original = new byte[3];
			if(stream.read(original, 0, original.Length) != original.Length || System.Text.Encoding.UTF8.GetString(original) != "abc")
				throw new InvalidOperationException("AppendWithNewline changed the file before a write.");
			byte[] appended = System.Text.Encoding.UTF8.GetBytes("d");
			stream.write(appended, 0, appended.Length);
		}
		assertFileContents(newlinePath, "abc" + Environment.NewLine + "d");

		string priorNewlinePath = System.IO.Path.Combine(testDirectory, "append-prior-newline.txt");
		System.IO.File.WriteAllText(priorNewlinePath, "abc");
		using(FileStream _ = new(priorNewlinePath, EntryAccessMode.Open | EntryAccessMode.AppendWithPriorNewline | EntryAccessMode.Read)) { }
		assertFileContents(priorNewlinePath, "abc" + Environment.NewLine);

		string resetPath = System.IO.Path.Combine(testDirectory, "append-reset.txt");
		System.IO.File.WriteAllText(resetPath, "abcdef");
		using(FileStream stream = new(resetPath, EntryAccessMode.Open | EntryAccessMode.AppendPositionReset | EntryAccessMode.Read))
		{
			byte[] replacement = System.Text.Encoding.UTF8.GetBytes("xy");
			stream.write(replacement, 0, replacement.Length);
		}
		assertFileContents(resetPath, "xycdef");

		string listingPath = System.IO.Path.Combine(testDirectory, "listing");
		System.IO.Directory.CreateDirectory(listingPath);
		System.IO.File.WriteAllText(System.IO.Path.Combine(listingPath, "include.txt"), string.Empty);
		System.IO.File.WriteAllText(System.IO.Path.Combine(listingPath, "exclude.bin"), string.Empty);
		System.IO.Directory.CreateDirectory(System.IO.Path.Combine(listingPath, "subdirectory"));
		Entry listing = new(listingPath);
		if(listing.listChildren()?.Count != 3
			|| listing.listFiles()?.Count != 2
			|| listing.listDirectories()?.Count != 1
			|| listing.listFiles(child => child.name.EndsWith(".txt", StringComparison.Ordinal))?.Count != 1
			|| listing.listChildren(child => child.name == "subdirectory")?.Count != 1)
			throw new InvalidOperationException("Filtered entry listing returned unexpected results.");
	}
	finally
	{
		System.IO.Directory.Delete(testDirectory, recursive: true);
	}

	static void assertFileContents(string path, string expected)
	{
		string actual = System.IO.File.ReadAllText(path);
		if(actual != expected)
			throw new InvalidOperationException($"Expected file contents '{expected}' but got '{actual}'.");
	}
}

class Abc : Convertible<Abc>
{
	public int a = 12;
	public int b = 22;
}
