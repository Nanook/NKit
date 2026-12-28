using NKitDataStore;

namespace Nanook.NKit.Steps.Shared
{
    internal sealed class DataStoreSwitchFormatter : DataStoreSingleAreaFormatter
    {
        public DataStoreSwitchFormatter(string path, string name, long shardSize, IStepContext context, int blockSize, string setName)
            : base(path, name, shardSize, context, blockSize, setName, context.ImageInfo.ContainerType is ContainerType.Xci or ContainerType.Xcz ? ImageFormat.Xci : ImageFormat.Nsp) { }

        public override AreaMetadata BuildAreaMetadata(ScanArea area)
        {
            AreaMetadata metadata = new AreaMetadata();
            metadata.Set(AreaValueType.FsType, area.FsInfo is Nintendo.Switch.StandardXci ? "HFS0" : "PFS0");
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
