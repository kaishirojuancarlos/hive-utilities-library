using System.Text;
using hive.data;
using hive.io;
using hive.io.filesystem;
using FileStream = hive.io.FileStream;

Entry file = new Entry("test.txt");
FileStream stream = file.asFileStream(FileAccessMode.AppendWithNewline | FileAccessMode.Read);
PrintStream pStream = stream.asPrintStream();

pStream.print("TEST!");
pStream.flush();

new DataStream(pStream)
	.writeString("Secondary Test!");

InputBufferStream bs = pStream.asInputBufferStream();
PrintStream ps = bs.asPrintStream();

string data = ps.readFormatted();
Console.WriteLine($":: {data}");

pStream.close();
ps.close();
