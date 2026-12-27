using NKitDataStore;
using NKitDataStore.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;

namespace Nanook.NKit.Steps.Shared
{
    /// <summary>Single filesystems with absolute file offsets and no sector transformations.</summary>
    internal abstract class DataStoreSingleAreaFormatter : IDataStoreSystemFormatter
    {
        protected readonly IImageWriter _imageWriter;
        protected readonly IStepContext _context;
        private readonly IDataStore _dataStore;

        public string ImageFileName { get; }

        protected DataStoreSingleAreaFormatter(string dedupePath, string imageName, long shardSize, IStepContext context, int blockSize, string setName, ImageFormat format)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            if (!Directory.Exists(dedupePath))
                Directory.CreateDirectory(dedupePath);

            string resolvedSetName = setName ?? context.SystemType.ToString();
            _dataStore = new DataStore(dedupePath);
            if (_dataStore.GetSetInfo(resolvedSetName) == null)
                _dataStore.CreateSet(resolvedSetName, shardSize, blockSize);

            ImageFileName = Container.DataStoreAsIso.GetImageFileName(imageName, format);
            _imageWriter = _dataStore.AddImage(resolvedSetName, imageName, context.SystemType.ToString(), format);
            _imageWriter.CompressionParallelism = 16;
        }

        public DataStride GetStrideForPartition(int partitionId) => null;
        public long GetPartitionImageOffset(int partitionId) => 0;

        public abstract AreaMetadata BuildAreaMetadata(ScanArea scanArea);
        public abstract void ProcessSection(ISection section);
        public abstract bool ShouldPreserveFile(ISection section, IFsFile file);
        public abstract void BuildFileSystemYaml(Scan scan);

        public Stream BeginFileWrite(long imageOffset, BlockType type, DataStride stride, long? strideOriginOffset = null) =>
            // Use imageOffset as offsetStart to group writes by absolute image offset
            _imageWriter.BeginWriteStream(offset: imageOffset, type: type, offsetStart: imageOffset, strideOriginOffset: strideOriginOffset);

        public void FinalizeFileWrite(long imageOffset, Stream stream) =>
            // ImageWriter commits the stream on disposal.
            stream?.Dispose();

        public long ToImageOffsetFromFsOffsets(long partitionImageOffset, long fsOffset) =>
            partitionImageOffset + fsOffset;

        public void FinaliseSectionAndPersistBlockPadding(long imageOffset, ISection section, bool isFs, DataStride stride)
        {
        }

        public void CreateAreas(IEnumerable<ScanArea> areas)
        {
            if (_imageWriter == null || areas == null) return;
            foreach (ScanArea sra in areas)
            {
                try
                {
                    AreaMetadata meta = BuildAreaMetadata(sra);
                    uint crc = sra.Crc;
                    ulong xx = 0;
                    AreaInfo ai = sra.AreaInfo;
                    int sectionSize = ai.SectionSize;

                    _imageWriter.CreateArea(sra.ImageOffset, sra.Size, crc, xx, sectionSize, meta);
                }
                catch (System.Exception ex)
                {
                    _context?.Log?.Info(() => $"CreateArea failed for offset {sra.ImageOffset:X}: {ex.Message}");
                }
            }
        }

        public void FinalizeImage(long size, uint crc, ulong xxHash)
        {
            try
            {
                _imageWriter?.FinalizeImage(size, crc, xxHash);
            }
            catch (Exception ex)
            {
                _context?.Log?.Error(() => $"FinalizeImage failed: {ex.Message}");
                throw;
            }
        }

        public bool AlreadyExists => _imageWriter?.AlreadyExists ?? false;
        public void SetCancellationToken(System.Threading.CancellationToken cancellationToken) => _imageWriter?.SetCancellationToken(cancellationToken);

        public void Dispose()
        {
            try { _imageWriter?.Dispose(); } catch { }
            try { _dataStore?.Dispose(); } catch { }
        }
    }
}