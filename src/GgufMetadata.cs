using System;
using System.IO;
using System.Text;

namespace L1nyux {
internal static class GgufMetadata {
    const uint StringType=8,ArrayType=9;

    internal static string Architecture(BinaryReader reader) {
        if(Encoding.ASCII.GetString(reader.ReadBytes(4))!="GGUF")
            throw new InvalidDataException("该文件缺少 GGUF 文件头，请选择 GGUF 模型权重。");
        uint version=reader.ReadUInt32();
        if(version!=2&&version!=3)throw new InvalidDataException("该 GGUF 版本或字节序不受支持。");
        if(reader.ReadUInt64()==0)throw new InvalidDataException("该 GGUF 不包含模型张量。");
        ulong count=reader.ReadUInt64();
        if(count>Remaining(reader)/13)throw InvalidMetadata();
        for(ulong i=0;i<count;i++) {
            string key=ReadShortString(reader,128);
            uint type=reader.ReadUInt32();
            if(key=="general.architecture") {
                if(type!=StringType)throw InvalidMetadata();
                string architecture=ReadShortString(reader,128);
                if(String.IsNullOrWhiteSpace(architecture))throw InvalidMetadata();
                return architecture;
            }
            if(type==ArrayType) {
                uint elementType=reader.ReadUInt32();
                SkipValues(reader,elementType,reader.ReadUInt64());
            } else SkipValues(reader,type,1);
        }
        throw new InvalidDataException("GGUF 文件缺少模型架构信息。");
    }

    static InvalidDataException InvalidMetadata(){return new InvalidDataException("GGUF 元数据无效或不完整。");}
    static ulong Remaining(BinaryReader reader){return (ulong)(reader.BaseStream.Length-reader.BaseStream.Position);}
    static void Skip(BinaryReader reader,ulong size) {
        if(size>Remaining(reader))throw InvalidMetadata();
        reader.BaseStream.Seek((long)size,SeekOrigin.Current);
    }
    static string ReadShortString(BinaryReader reader,int maxBytes) {
        ulong length=reader.ReadUInt64();
        if(length>Remaining(reader))throw InvalidMetadata();
        if(length>(ulong)maxBytes){Skip(reader,length);return null;}
        return Encoding.UTF8.GetString(reader.ReadBytes((int)length));
    }
    static void SkipValues(BinaryReader reader,uint type,ulong count) {
        if(type==StringType) {
            if(count>Remaining(reader)/8)throw InvalidMetadata();
            for(ulong i=0;i<count;i++)Skip(reader,reader.ReadUInt64());
            return;
        }
        uint size;
        switch(type) {
            case 0:case 1:case 7:size=1;break;
            case 2:case 3:size=2;break;
            case 4:case 5:case 6:size=4;break;
            case 10:case 11:case 12:size=8;break;
            default:throw InvalidMetadata();
        }
        if(count>Remaining(reader)/size)throw InvalidMetadata();
        Skip(reader,count*size);
    }
}
}
