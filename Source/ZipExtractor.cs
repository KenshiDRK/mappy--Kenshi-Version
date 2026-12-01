using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace mappy {
   /// <summary>
   /// Minimal ZIP reader (stored + deflate, zip64 aware). Needed because the project targets
   /// .NET 4.0, which has no System.IO.Compression.ZipFile.
   /// </summary>
   internal static class ZipExtractor {
      private class Entry {
         public string Name;
         public int Method;
         public long CompressedSize;
         public long Size;
         public long LocalHeaderOffset;
         public DateTime Modified;
      }

      /// <summary>Called with (entries done, total entries). Return false to cancel.</summary>
      public delegate bool ProgressCallback(int done, int total);

      /// <summary>
      /// Extracts every entry of the archive into destination.
      /// If stripRoot is not null and every entry starts with "stripRoot/", that prefix is removed.
      /// </summary>
      /// <returns>false if cancelled through the callback.</returns>
      public static bool Extract(string zipPath, string destination, string stripRoot, ProgressCallback progress) {
         string destFull = Path.GetFullPath(destination);
         if (!destFull.EndsWith(Path.DirectorySeparatorChar.ToString()))
            destFull += Path.DirectorySeparatorChar;

         using (FileStream fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536)) {
            BinaryReader br = new BinaryReader(fs);
            List<Entry> entries = ReadCentralDirectory(fs, br);

            string prefix = null;
            if (!string.IsNullOrEmpty(stripRoot)) {
               prefix = stripRoot.TrimEnd('/') + "/";
               foreach (Entry en in entries) {
                  if (!en.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                     prefix = null;
                     break;
                  }
               }
            }

            byte[] buffer = new byte[81920];
            for (int i = 0; i < entries.Count; i++) {
               if (progress != null && !progress(i, entries.Count))
                  return false;

               Entry en = entries[i];
               string name = en.Name.Replace('\\', '/');
               if (prefix != null)
                  name = name.Substring(prefix.Length);
               if (name.Length == 0)
                  continue;

               string target = Path.GetFullPath(Path.Combine(destFull, name.Replace('/', Path.DirectorySeparatorChar)));
               if (!target.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
                  throw new InvalidDataException("Unsafe path in archive: " + en.Name);

               if (name.EndsWith("/")) {
                  Directory.CreateDirectory(target);
                  continue;
               }
               Directory.CreateDirectory(Path.GetDirectoryName(target));

               //locate the data through the local header (its extra field length may differ from the central one)
               fs.Seek(en.LocalHeaderOffset, SeekOrigin.Begin);
               if (br.ReadUInt32() != 0x04034b50)
                  throw new InvalidDataException("Corrupt local header: " + en.Name);
               fs.Seek(22, SeekOrigin.Current);
               int nameLen = br.ReadUInt16();
               int extraLen = br.ReadUInt16();
               fs.Seek(nameLen + extraLen, SeekOrigin.Current);

               long written = 0;
               using (FileStream outFile = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 65536)) {
                  if (en.Method == 0) {
                     long remaining = en.CompressedSize;
                     while (remaining > 0) {
                        int read = fs.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                        if (read <= 0)
                           throw new EndOfStreamException("Unexpected end of archive: " + en.Name);
                        outFile.Write(buffer, 0, read);
                        remaining -= read;
                        written += read;
                     }
                  } else if (en.Method == 8) {
                     using (DeflateStream ds = new DeflateStream(new SubStream(fs, en.CompressedSize), CompressionMode.Decompress, true)) {
                        int read;
                        while ((read = ds.Read(buffer, 0, buffer.Length)) > 0) {
                           outFile.Write(buffer, 0, read);
                           written += read;
                        }
                     }
                  } else {
                     throw new NotSupportedException(string.Format("Unsupported compression method {0}: {1}", en.Method, en.Name));
                  }
               }
               if (written != en.Size)
                  throw new InvalidDataException("Size mismatch extracting: " + en.Name);
               try { File.SetLastWriteTime(target, en.Modified); } catch { }
            }
            if (progress != null)
               progress(entries.Count, entries.Count);
         }
         return true;
      }

      /// <summary>Returns the single top-level folder all entries share, or null.</summary>
      public static string GetCommonRoot(string zipPath) {
         using (FileStream fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            List<Entry> entries = ReadCentralDirectory(fs, new BinaryReader(fs));
            string root = null;
            foreach (Entry en in entries) {
               string name = en.Name.Replace('\\', '/');
               int slash = name.IndexOf('/');
               if (slash <= 0)
                  return null;
               string first = name.Substring(0, slash);
               if (root == null)
                  root = first;
               else if (!string.Equals(root, first, StringComparison.OrdinalIgnoreCase))
                  return null;
            }
            return root;
         }
      }

      private static List<Entry> ReadCentralDirectory(FileStream fs, BinaryReader br) {
         //find the end of central directory record (max comment 65535 bytes)
         long len = fs.Length;
         int scan = (int)Math.Min(len, 65535 + 22);
         fs.Seek(len - scan, SeekOrigin.Begin);
         byte[] tail = br.ReadBytes(scan);
         int eocd = -1;
         for (int i = tail.Length - 22; i >= 0; i--) {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4b && tail[i + 2] == 0x05 && tail[i + 3] == 0x06) {
               eocd = i;
               break;
            }
         }
         if (eocd < 0)
            throw new InvalidDataException("The file is not a valid zip archive.");

         long eocdPos = len - scan + eocd;
         long count = BitConverter.ToUInt16(tail, eocd + 10);
         long cdOffset = BitConverter.ToUInt32(tail, eocd + 16);

         //zip64 end of central directory locator sits right before the EOCD
         if ((count == 0xFFFF || cdOffset == 0xFFFFFFFF) && eocdPos >= 20) {
            fs.Seek(eocdPos - 20, SeekOrigin.Begin);
            if (br.ReadUInt32() == 0x07064b50) {
               br.ReadUInt32();
               long z64 = (long)br.ReadUInt64();
               fs.Seek(z64, SeekOrigin.Begin);
               if (br.ReadUInt32() != 0x06064b50)
                  throw new InvalidDataException("Corrupt zip64 directory.");
               fs.Seek(28, SeekOrigin.Current);
               count = (long)br.ReadUInt64();
               br.ReadUInt64();
               cdOffset = (long)br.ReadUInt64();
            }
         }

         Encoding cp437;
         try { cp437 = Encoding.GetEncoding(437); } catch { cp437 = Encoding.Default; }

         List<Entry> entries = new List<Entry>();
         fs.Seek(cdOffset, SeekOrigin.Begin);
         for (long i = 0; i < count; i++) {
            if (br.ReadUInt32() != 0x02014b50)
               throw new InvalidDataException("Corrupt central directory.");
            br.ReadUInt16(); //version made by
            br.ReadUInt16(); //version needed
            int flags = br.ReadUInt16();
            Entry en = new Entry();
            en.Method = br.ReadUInt16();
            int time = br.ReadUInt16();
            int date = br.ReadUInt16();
            br.ReadUInt32(); //crc
            en.CompressedSize = br.ReadUInt32();
            en.Size = br.ReadUInt32();
            int nameLen = br.ReadUInt16();
            int extraLen = br.ReadUInt16();
            int commentLen = br.ReadUInt16();
            br.ReadUInt16(); //disk
            br.ReadUInt16(); //internal attr
            br.ReadUInt32(); //external attr
            en.LocalHeaderOffset = br.ReadUInt32();
            byte[] nameBytes = br.ReadBytes(nameLen);
            en.Name = ((flags & 0x800) != 0 ? Encoding.UTF8 : cp437).GetString(nameBytes).Replace('\\', '/');
            byte[] extra = br.ReadBytes(extraLen);
            br.ReadBytes(commentLen);

            //zip64 extended information
            int p = 0;
            while (p + 4 <= extra.Length) {
               int id = BitConverter.ToUInt16(extra, p);
               int size = BitConverter.ToUInt16(extra, p + 2);
               if (id == 0x0001) {
                  int q = p + 4;
                  if (en.Size == 0xFFFFFFFF && q + 8 <= extra.Length) { en.Size = (long)BitConverter.ToUInt64(extra, q); q += 8; }
                  if (en.CompressedSize == 0xFFFFFFFF && q + 8 <= extra.Length) { en.CompressedSize = (long)BitConverter.ToUInt64(extra, q); q += 8; }
                  if (en.LocalHeaderOffset == 0xFFFFFFFF && q + 8 <= extra.Length) { en.LocalHeaderOffset = (long)BitConverter.ToUInt64(extra, q); }
               }
               p += 4 + size;
            }

            try {
               en.Modified = new DateTime(((date >> 9) & 0x7F) + 1980, Math.Max(1, (date >> 5) & 0x0F), Math.Max(1, date & 0x1F),
                  (time >> 11) & 0x1F, (time >> 5) & 0x3F, (time & 0x1F) * 2);
            } catch {
               en.Modified = DateTime.Now;
            }
            entries.Add(en);
         }
         return entries;
      }

      /// <summary>Read-only window over part of another stream, so DeflateStream can't read past an entry.</summary>
      private class SubStream : Stream {
         private readonly Stream m_base;
         private long m_remaining;

         public SubStream(Stream baseStream, long length) {
            m_base = baseStream;
            m_remaining = length;
         }

         public override int Read(byte[] buffer, int offset, int count) {
            if (m_remaining <= 0)
               return 0;
            int read = m_base.Read(buffer, offset, (int)Math.Min(count, m_remaining));
            m_remaining -= read;
            return read;
         }

         public override bool CanRead { get { return true; } }
         public override bool CanSeek { get { return false; } }
         public override bool CanWrite { get { return false; } }
         public override void Flush() { }
         public override long Length { get { throw new NotSupportedException(); } }
         public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
         public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
         public override void SetLength(long value) { throw new NotSupportedException(); }
         public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
      }
   }
}
