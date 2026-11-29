using hive.data;
using hive.io;
using hive.io.filesystem;
using FileStream = hive.io.FileStream;

Entry file = new Entry("test.txt");
FileStream stream = new FileStream(file);
using(DataStream ds = new DataStream(stream))
{
	ds.writeString("ALARIC!");
	ds.flush();
}
Console.WriteLine(file.absolutePath);
