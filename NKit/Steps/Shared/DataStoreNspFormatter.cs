using NKitDataStore;

namespace Nanook.NKit.Steps.Shared
{
    internal sealed class DataStoreNspFormatter : DataStoreSingleAreaFormatter
    {
        public DataStoreNspFormatter(string path, string name, long shardSize, IStepContext context, int blockSize, string setName)
            : base(path, name, shardSize, context, blockSize, setName, ImageFormat.Nsp) { }

        public override AreaMetadata BuildAreaMetadata(ScanArea area)
        {
            AreaMetadata metadata = new AreaMetadata();
            metadata.Set(AreaValueType.FsType, "PFS0");
            return metadata;
        }

        // Every byte (including the header) belongs to one file. No gap regeneration.
        public override void ProcessSection(ISection section) { }
        public override bool ShouldPreserveFile(ISection section, IFsFile file) => file != null;

        public override void BuildFileSystemYaml(Scan scan)
        {
            FsYaml yaml = new FsYaml();
            FsYamlNode root = yaml.AddFileSystem(".", 0);
            foreach (IFsFile file in scan.Areas[0].FsInfo.FileSystem.Files)
                if (!file.IsSystemFile)
                    root.AddFileByPath(file.FullName, file.FsOffset, file.FsSize, file.XxHash, file.Crc);
            _imageWriter.WriteFile(DataStore.FileSystemNkfsRootPath, NkFs.FromFsYaml(yaml).ToBytes(), isSystem: true);
        }
    }
}
