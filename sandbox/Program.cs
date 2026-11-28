using hive.data;
using hive.io;

StringStream ss = new StringStream();
ByteStream bs = new ByteStream(parentOutput: ss);
ByteStream b0 = new ByteStream(bs);
StringStream stringStream = new StringStream(parentOutput: b0);
Console.WriteLine(bs.size);
stringStream.write(new string("ALARIC!"));
string data = ss.asLogString;
Console.WriteLine(data);
Console.WriteLine(bs.size);
