using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Blocklisting;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.MediaFiles.TorrentInfo;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.Download.DownloadClientTests.TorrentClientBaseTests
{
    [TestFixture]
    public class TorrentClientBaseFixture : DownloadClientFixtureBase<TestTorrentClient>
    {
        [SetUp]
        public void Setup()
        {
            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Setup(s => s.GetHashFromTorrentFile(It.IsAny<byte[]>()))
                  .Returns("HASH");

            InitLogging();
        }

        private IIndexer CreateIndexerWithFailDownloads(params FailDownloads[] failDownloads)
        {
            var indexer = CreateIndexer();

            indexer.Definition = new IndexerDefinition
            {
                Settings = new TestTorrentIndexerSettings
                {
                    RejectTorrentFilesWithBlockedExtensionsWhileGrabbing = true,
                    FailDownloads = failDownloads.Cast<int>().ToList()
                }
            };

            return indexer;
        }

        private void GivenTorrentFiles(params string[] fileNames)
        {
            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Setup(s => s.GetFileNamesFromTorrentFile(It.IsAny<byte[]>()))
                  .Returns(new List<string>(fileNames));
        }

        [Test]
        public void should_blocklist_and_throw_when_torrent_contains_dangerous_file()
        {
            var remoteEpisode = CreateRemoteEpisode();
            var indexer = CreateIndexerWithFailDownloads(FailDownloads.Executables, FailDownloads.PotentiallyDangerous);

            GivenTorrentFiles("Droned.S01E01.Pilot.1080p.WEB-DL-DRONE.exe");

            Assert.ThrowsAsync<ReleaseBlockedException>(async () => await Subject.Download(remoteEpisode, indexer));

            Mocker.GetMock<IBlocklistService>()
                  .Verify(s => s.Block(remoteEpisode, It.IsAny<string>(), It.IsAny<string>()), Times.Once());

            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_blocklist_and_throw_when_torrent_contains_dangerous_file_when_preferring_torrent_files()
        {
            Subject.SetPreferTorrentFile(true);

            var remoteEpisode = CreateRemoteEpisode();
            var indexer = CreateIndexerWithFailDownloads(FailDownloads.Executables);

            GivenTorrentFiles("Droned.S01E01.Pilot.1080p.WEB-DL-DRONE.exe");

            Assert.ThrowsAsync<ReleaseBlockedException>(async () => await Subject.Download(remoteEpisode, indexer));

            Mocker.GetMock<IBlocklistService>()
                  .Verify(s => s.Block(remoteEpisode, It.IsAny<string>(), It.IsAny<string>()), Times.Once());

            ExceptionVerification.ExpectedWarns(1);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void should_reject_magnet_only_when_inspection_required(bool preferTorrentFile)
        {
            Subject.SetPreferTorrentFile(preferTorrentFile);
            var remoteEpisode = CreateRemoteEpisode();
            remoteEpisode.Release.DownloadUrl = "magnet:?xt=urn:btih:c12fe1c06bba254a9dc9f519b335aa7c1367a88a";

            Assert.ThrowsAsync<ReleaseInspectionException>(async () => await Subject.Download(remoteEpisode, CreateIndexerWithFailDownloads(FailDownloads.Executables)));

            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Verify(s => s.GetFileNamesFromTorrentFile(It.IsAny<byte[]>()), Times.Never());
            Mocker.GetMock<IBlocklistService>()
                  .Verify(s => s.Block(It.IsAny<RemoteEpisode>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never());
        }

        [Test]
        public async Task should_allow_magnet_when_no_inspection_categories_selected()
        {
            var remoteEpisode = CreateRemoteEpisode();
            remoteEpisode.Release.DownloadUrl = "magnet:?xt=urn:btih:c12fe1c06bba254a9dc9f519b335aa7c1367a88a";

            await Subject.Download(remoteEpisode, CreateIndexerWithFailDownloads());

            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Verify(s => s.GetFileNamesFromTorrentFile(It.IsAny<byte[]>()), Times.Never());
            Mocker.GetMock<IBlocklistService>()
                  .Verify(s => s.Block(It.IsAny<RemoteEpisode>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never());
        }

        [Test]
        public void should_inspect_torrent_even_when_client_prefers_magnet()
        {
            var remoteEpisode = CreateRemoteEpisode();
            remoteEpisode.Release = new TorrentInfo
            {
                Title = _title,
                DownloadUrl = _downloadUrl,
                MagnetUrl = "magnet:?xt=urn:btih:c12fe1c06bba254a9dc9f519b335aa7c1367a88a"
            };

            GivenTorrentFiles("setup.exe");

            Assert.ThrowsAsync<ReleaseBlockedException>(async () => await Subject.Download(remoteEpisode, CreateIndexerWithFailDownloads(FailDownloads.Executables)));

            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Verify(s => s.GetFileNamesFromTorrentFile(It.IsAny<byte[]>()), Times.Once());

            ExceptionVerification.ExpectedWarns(1);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void should_reject_invalid_torrent_hash_without_handoff_or_blocklisting(bool preferTorrentFile)
        {
            Subject.SetPreferTorrentFile(preferTorrentFile);
            var remoteEpisode = CreateRemoteEpisode();
            remoteEpisode.Release = new TorrentInfo
            {
                Title = _title,
                DownloadUrl = _downloadUrl,
                MagnetUrl = "magnet:?xt=urn:btih:c12fe1c06bba254a9dc9f519b335aa7c1367a88a"
            };
            var error = new InvalidOperationException("Invalid torrent metadata");
            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Setup(s => s.GetHashFromTorrentFile(It.IsAny<byte[]>()))
                  .Throws(error);

            var refusal = Assert.ThrowsAsync<ReleaseInspectionException>(async () => await Subject.Download(remoteEpisode, CreateIndexerWithFailDownloads(FailDownloads.Executables)));

            Assert.That(refusal.InnerException, Is.SameAs(error));
            Assert.That(Subject.AddCalls, Is.Zero);
            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Verify(s => s.GetFileNamesFromTorrentFile(It.IsAny<byte[]>()), Times.Never());
            Mocker.GetMock<IBlocklistService>()
                  .Verify(s => s.Block(It.IsAny<RemoteEpisode>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never());
        }

        [TestCase(null)]
        [TestCase("")]
        public void should_reject_missing_torrent_hash_when_inspection_required(string hash)
        {
            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Setup(s => s.GetHashFromTorrentFile(It.IsAny<byte[]>()))
                  .Returns(hash);

            Assert.ThrowsAsync<ReleaseInspectionException>(async () => await Subject.Download(CreateRemoteEpisode(), CreateIndexerWithFailDownloads(FailDownloads.Executables)));

            Assert.That(Subject.AddCalls, Is.Zero);
            Mocker.GetMock<IBlocklistService>()
                  .Verify(s => s.Block(It.IsAny<RemoteEpisode>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never());
        }

        [Test]
        public void should_preserve_native_hash_error_without_inspection()
        {
            var error = new InvalidOperationException("Invalid torrent metadata");
            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Setup(s => s.GetHashFromTorrentFile(It.IsAny<byte[]>()))
                  .Throws(error);

            var failure = Assert.ThrowsAsync<InvalidOperationException>(async () => await Subject.Download(CreateRemoteEpisode(), CreateIndexerWithFailDownloads()));

            Assert.That(failure, Is.SameAs(error));
            Assert.That(Subject.AddCalls, Is.Zero);
        }

        [Test]
        public void should_reject_unreadable_file_list_without_blocklisting()
        {
            var remoteEpisode = CreateRemoteEpisode();
            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Setup(s => s.GetFileNamesFromTorrentFile(It.IsAny<byte[]>()))
                  .Throws(new InvalidOperationException("Invalid file list"));

            Assert.ThrowsAsync<ReleaseInspectionException>(async () => await Subject.Download(remoteEpisode, CreateIndexerWithFailDownloads(FailDownloads.Executables)));

            Mocker.GetMock<IBlocklistService>()
                  .Verify(s => s.Block(It.IsAny<RemoteEpisode>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never());
        }

        [Test]
        public void should_reject_empty_file_list_without_blocklisting()
        {
            GivenTorrentFiles();

            Assert.ThrowsAsync<ReleaseInspectionException>(async () => await Subject.Download(CreateRemoteEpisode(), CreateIndexerWithFailDownloads(FailDownloads.Executables)));

            Mocker.GetMock<IBlocklistService>()
                  .Verify(s => s.Block(It.IsAny<RemoteEpisode>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never());
        }

        [Test]
        public async Task should_not_check_torrent_files_when_fail_downloads_is_empty()
        {
            var remoteEpisode = CreateRemoteEpisode();
            var indexer = CreateIndexer();

            indexer.Definition = new IndexerDefinition
            {
                Settings = new TestTorrentIndexerSettings
                {
                    RejectTorrentFilesWithBlockedExtensionsWhileGrabbing = true,
                    FailDownloads = new List<int>()
                }
            };

            await Subject.Download(remoteEpisode, indexer);

            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Verify(s => s.GetFileNamesFromTorrentFile(It.IsAny<byte[]>()), Times.Never());
        }

        [Test]
        public async Task should_not_check_torrent_files_when_reject_setting_is_disabled()
        {
            var remoteEpisode = CreateRemoteEpisode();
            var indexer = CreateIndexer();

            indexer.Definition = new IndexerDefinition
            {
                Settings = new TestTorrentIndexerSettings
                {
                    RejectTorrentFilesWithBlockedExtensionsWhileGrabbing = false,
                    FailDownloads = new List<int> { (int)FailDownloads.Executables }
                }
            };

            await Subject.Download(remoteEpisode, indexer);

            Mocker.GetMock<ITorrentFileInfoReader>()
                  .Verify(s => s.GetFileNamesFromTorrentFile(It.IsAny<byte[]>()), Times.Never());
        }

        [Test]
        public void should_blocklist_and_throw_when_user_defined_extension_matched_case_insensitively()
        {
            Mocker.GetMock<IConfigService>()
                  .SetupGet(s => s.UserRejectedExtensions)
                  .Returns("nfo");

            var remoteEpisode = CreateRemoteEpisode();
            var indexer = CreateIndexerWithFailDownloads(FailDownloads.UserDefinedExtensions);

            GivenTorrentFiles("Droned.S01E01.Pilot.1080p.WEB-DL-DRONE.NFO");

            Assert.ThrowsAsync<ReleaseBlockedException>(async () => await Subject.Download(remoteEpisode, indexer));

            Mocker.GetMock<IBlocklistService>()
                  .Verify(s => s.Block(remoteEpisode, It.IsAny<string>(), It.IsAny<string>()), Times.Once());

            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_include_all_rejection_groups_in_blocklist_message()
        {
            Mocker.GetMock<IConfigService>()
                  .SetupGet(s => s.UserRejectedExtensions)
                  .Returns("nfo");

            var remoteEpisode = CreateRemoteEpisode();
            var indexer = CreateIndexerWithFailDownloads(FailDownloads.Executables, FailDownloads.PotentiallyDangerous, FailDownloads.UserDefinedExtensions);

            GivenTorrentFiles(
                "Droned.S01E01.Pilot.1080p.WEB-DL-DRONE.mkv",
                "setup.exe",
                "payload.lnk",
                "info.nfo");

            Assert.ThrowsAsync<ReleaseBlockedException>(async () => await Subject.Download(remoteEpisode, indexer));

            Mocker.GetMock<IBlocklistService>()
                  .Verify(
                      s => s.Block(
                          remoteEpisode,
                          It.Is<string>(msg =>
                              msg.Contains("potentially dangerous") &&
                              msg.Contains("executables") &&
                              msg.Contains("user defined")),
                          It.IsAny<string>()),
                      Times.Once());

            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public async Task should_not_blocklist_when_torrent_contains_only_safe_files()
        {
            var remoteEpisode = CreateRemoteEpisode();
            var indexer = CreateIndexerWithFailDownloads(FailDownloads.Executables, FailDownloads.PotentiallyDangerous);

            GivenTorrentFiles("Droned.S01E01.Pilot.1080p.WEB-DL-DRONE.mkv", "Sample/sample.mkv");

            await Subject.Download(remoteEpisode, indexer);

            Mocker.GetMock<IBlocklistService>()
                  .Verify(s => s.Block(It.IsAny<RemoteEpisode>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never());
        }
    }
}
