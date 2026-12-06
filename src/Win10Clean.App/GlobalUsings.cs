// .NET 10 的隐式 using 不再包含 System.IO，这个项目里到处都要读写文件，统一在这里引入。
global using System.IO;
