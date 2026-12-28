namespace Sharpy.Unity.Editor.Tests
{
    // Usings are inside the namespace so BCL names (Path, List, Math, ...) win
    // over same-named Sharpy.* root types from the referenced Sharpy.Core.dll.
    using System;
    using System.IO;
    using System.IO.Compression;
    using System.Linq;
    using NUnit.Framework;

    public class SharpyAssemblyMetadataTests
    {
        // Every assembly the editor has loaded from disk, against what the
        // runtime says: small and large tables, with and without generics.
        [Test]
        public void ReferencedAssemblies_MatchesReflection()
        {
            int compared = 0;

            foreach (System.Reflection.Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name = loaded.GetName().Name;

                // The runtime's own answer for its core libraries can differ
                // from the file; scripts, packages and modules are what matters.
                if (loaded.IsDynamic
                    || string.IsNullOrEmpty(loaded.Location)
                    || !(name.StartsWith("Sharpy.") || name.StartsWith("UnityEngine.") || name.StartsWith("nunit.")))
                {
                    continue;
                }

                CollectionAssert.AreEquivalent(
                    loaded.GetReferencedAssemblies().Select(reference => reference.Name).ToArray(),
                    SharpyAssemblyMetadata.ReferencedAssemblies(File.ReadAllBytes(loaded.Location)),
                    name);
                compared++;
            }

            // At least the package's editor, runtime and test assemblies.
            Assert.GreaterOrEqual(compared, 3);
        }

        [Test]
        public void ReferencedAssemblies_NotAnAssembly_None()
        {
            CollectionAssert.IsEmpty(SharpyAssemblyMetadata.ReferencedAssemblies(new byte[0]));
            CollectionAssert.IsEmpty(SharpyAssemblyMetadata.ReferencedAssemblies(new byte[4096]));
        }

        [Test]
        public void ReferencedAssemblies_TruncatedAssembly_None()
        {
            byte[] image = File.ReadAllBytes(typeof(SharpyAssemblyMetadataTests).Assembly.Location);

            CollectionAssert.IsNotEmpty(SharpyAssemblyMetadata.ReferencedAssemblies(image));
            CollectionAssert.IsEmpty(SharpyAssemblyMetadata.ReferencedAssemblies(image.Take(600).ToArray()));
        }

        // One 3.5 KB assembly built three times by the .NET 10 SDK's csc,
        // gzipped. From:
        //   namespace NativeInput { public static class Quality {
        //       public static int Set(int level) { return "a".Length + level; }
        //       public static int Get() { return 7; } } }
        // BodyEdited: Set returns level * 3 + "another literal".Length * (level - 40000).
        // MemberAdded: Quality also has public static int Seven() { return 7; }.
        private const string Baseline =
            "H4sIAAAAAAAC/+1WTWwbRRT+Zu04jtMUp1GrFki7bZoSUjCu4kpUqkriOCRB+beTBnpI1/bEWbTetXbH+VEEKkjQC4ccEOLAgRsc"
            + "e+ihAiEOCIlKzZlTJVT1irhwoojwZnb9EzdSAYkDoi+ZN++9efPme28n8zL91g5CAMI09vaAO/BpGE+mGzQOn/rqMG537J6+w6Z2"
            + "T+fWTE+vuE7JNcp6wbBtR+h5rrtVWzdtPTOb1ctOkSe6umJngxhzY8AUC+HB/KPvanF/whm9kyWBCPxBtNBPTK8DiytZ83EDjVmB"
            + "0nwxhOEPpKv8bcz1ySeKOxskfEs7IMnrwCGaHhLg5/E3iPBFm9Qo6RNNekLwTUHzcluQV6SBuynE9YTruQUE2IaDRKP7/cg8nHC5"
            + "5RR8rBKzinXoMb90K8xUvz9PqC1t+JwOzdAZDP+MzmgDlEkMg1cCQQu9Q7HCg7TWk9RwBCp2N1zilYF2ctGWY+cRGZTrDO219V7f"
            + "mM6+kWYBGpnOeiqRTAwlhy5ckpY2WMQ/puW+d/2cd6ScFa5plzzpsRPyy9W3mMWnIf/b940vTmZo/pL0z6Setpx8gJ9CsKtHNXRI"
            + "5Tc2hGN+LWJB6VnTLLF2BHJtAPeDOYKbOMoi+ELxa9DYM7jIpH1AWb7GzyRfY5KPKtlS8vckox5N5c7iBCPDTtQ1hyJITcN7pN1k"
            + "26yf5BDO4Ve8gDl5n/Dh8d8pGsObdU3utpT2CTbYIGkfBZrHXlEXhuFHykh6dkPuPkE8hheVPEI8jgtKnsc9PEsnHcEOEujEEPEe"
            + "XCb+HGU6ij4UiceIF5RcCOTzMCmT8I3WW7PNZOUbd+6kqreiy9NOsWrxK7C58IRhFw23iLFynheLvDgi6Evnq4Jj1ClXTIu749zm"
            + "riGal+rSomeUeMOe4flqqWTkrSbbAl/NGqtcbC3QmV5reEOYjr3ALWNTSU3rC1VbmGUu3Wgpb1qm2Gqs+vcRJS5WprhdEmuw+Dq3"
            + "MEO+63zSrlRFomhZyG55gpexxF2PwiNREI4bGBMZ0yjZjifMglczBYcmarlnubtuFrgXZEZHUu1InTYLruM5q4I8i3zENqwtz/Qa"
            + "dckZLkHzMJt/mxcExrlAlkYTOsxXDZmSfFQN9VkeTj/qzd89NfP+3R8ebH+bvoSwzlg0pIO1kdDdrXhvqF3ZotF72z17uy/fn9ci"
            + "0TBYNCr/KqMseMhOyouZ045ddY3KjGOPbRZ4RdY3t+Y6Gx4jv3Z1NcKSn2Pqpmq0oWvEspyN6aolzIrFydAxaa9x16SvD9rUedD7"
            + "FG/RB/obcrrWYw6gVH+ztjLquBnLmjZMG2Wv4Licqw8oaa+fYsTxnySmgB/3u+g+uyx98gB7rXcsU3PJNfWvnJYivoQsVoiPYYGk"
            + "Seq0M6RPEn/d77r4JvzLHwd1m9ea+nprW86ok5dgwKU4JvUATjFtrNK7KOms2pWjVYOsHq0bEOTnkObTrfBt+ZASJkFeJtlLB0Ta"
            + "UT7J+k8KeVkDvKTeqpp/hoZHb5uMU9l3jq5qFm3yXaLhknfDJ0lvZmPIHh0nf4lBKF+bsNNDQbxMOpQkz1gPkFZQJT1Br6uleuGA"
            + "wjZFqyW1c5ROqmBLoSthDSLANaHOmQ3sZnBODaf9l89LqfzmKI5DtirVQTyWZWuOr6o9I+ThkWeZqmoRQv2J+57Sv0C6/39V7uLT"
            + "Uvwf6U+fu4LEAA4AAA==";

        private const string BodyEdited =
            "H4sIAAAAAAAC/+1WzW8bRRT/zdpJNukHCVGrFmi7bZoSUjCukiKQquIkDmmqfDV2Ptoe0rU9cRatd63dsZOogIoQ9JpDhVSpQtyo"
            + "kJCKlEMFghPcEq5cqMQ/gLhwQAgR3syu7W1qqYCEhERfMm/ee/Pmfe2bGU9e2UAMQJzGzg5wHwGk8Hi4QWP/sS/2Y7N9+/h9NrF9"
            + "PLti+UbZc4ueWTLypuO4wshxw6s4huUY6emMUXILPLFvX8fJ0MbMKDDBYvj164vv1ez+iBPGHpYEWhEMgmovIaMeWKeitSBuoDGr"
            + "oLSAjCH1vlSV/425Pik4SXanw4TvaU2SvAbspUknvefwN4Di0yOsTvyFCJ8QfE3Q/FZLmFdrI+6IiWsJz/fyCGNLhYnqD+uROJXw"
            + "uO3mg1hlzMrW3kf0hneHudgbzBfUlhbclU7JB8M/gxNaH2XSgf7zIaHF3iZb8X5a607GVQ2J74J2+IpHRLmvjbQ0I3UHuHxlseM0"
            + "Wvu7kwxtNb0jSoThzMVhFkYl06oOJpKJgeTAmdekpAU24Vu03PNOkPuGpDPCs5yiLzU2qMllz/XMZbAZC3qgZ2xuPE3zN8Tfkfyw"
            + "7ebCPMgEWzigoV0yv7EBHAxq0hF+AhaZZaztIV0bwINwbsVNHGCt+EThq9DYUzjLpLxPSb7ET0RfZRKPKNpW9LdEo25N5c46KYw0"
            + "O1znXLIgOQ3vEneTXWe9RMdwCr/geczIvsIHh34nawyX65zcbSvuQ6yyfuJuhZzPXlaNw/A9ZSQ1uyB3HybcgRcUPUS4E2cUfQlb"
            + "eIY8PY0NJLAHA4S7cY7ws5TpCHpQINxBOK/ofEifhkWZxG/s7p7rTFa+0XtHVb0VnJt0CxWbn4fDhS9Mp2B6BYyWcrxQ4IUhQV86"
            + "VxEcI26pbNncG+MO90wRXapTc75Z5A15mucqxaKZsyOyWb6cMZe5WJ8ln/5u86awXGeW2+aaoiLrsxVHWCUu1WgpZ9mWWG+sBv2I"
            + "IhdLE9wpihXYvMptTJFulY875YpIFGwbmXVf8BLmueeTeSTywvVCYSJtmUXH9YWV92ui0GmilnuGe1Urz/0wM3JJtSN20sp7ru8u"
            + "C9Is8CHHtNd9y2/UJWt6FJqP6dybPC8wxgUyNCLR4VLFlCnR9zhmwqH+E1gBh0d3lU3fVCjaVKcR+PS7V6q3f7g79vlHtz9e2Ep9"
            + "hrjBmB4zwFqI6OpS+EisTcl0fet69872Sw8uaa16HEzX6VTqOgsvu6OyabPawQXPLE+5zuhanpdl7bMrnrvqM9JrU20Tl/gUU12s"
            + "0YZ9Q7btrk5WbGGVbU6C9nFnhXsWdQZo055md1jnLn6it0Ev196hJrDYG+WWRlwvbduTpuWg5Oddj3P1cSXs9JKNTvzngKmgDgWv"
            + "6ENyWdZkE3nt7VikxyUbeb+y2iDheWSwRHgUs0SN00s7Rfw44TeCVxdfxX/+o9lr83rkXd/9LKeV53nqM4/sWNRtnGw6WKZ+VG+6"
            + "2pVVnejAp3WTOtOiVSe0cC++KS9QikmQlkXyYhNLG0onWf8bRE7WAC+qO6qmn6bh050m7ZQf8mOomukR3Xl1PvyITpLuysaQb3Qn"
            + "6csYgrPkqNM0RbhEPBQlfVTDSMuoEJ+gW9VWp65PxTZBq0W1c4Q8lbGuoivSWRVhXBeUn+lQboV+anE6f9nfoMpvhuy4JKtQHcQj"
            + "We7O8VW1Z4g0fNIsUVVtitB47L4n8C+AEfyeWjv7pBT/R/gTnGytewAOAAA=";

        private const string MemberAdded =
            "H4sIAAAAAAAC/+1Wy28bRRj/Zu04jtsUpxFVS2nZNk0b0uK6SkAgqpKHQx7K205anunanjiL1rvW7jhNhFol4nUBKSfUAwcOSHDM"
            + "IYdCQeKCuCQHTpwq8Q8gLpx6IPxmdv1IYqmAhIREv2S++V7zvXYyXyZe36AQEYWxdneJ7pEPffRoWMM68sw3R2irZefMPTa+cyaz"
            + "ZHp6yXUKrlHUc4ZtO0LPct0t27pp66mptF508jzR2ho7F/iYHiIaZyF67wL7seL3FzqrH2JJogj5C3CnE0ivJhZXtObnTVTbVVKa"
            + "T4ao7wNpKn9re3VTcAl+p4KCN7UGRd4kOizPwO5p+huA/KJ1bBT8SB2fEHxFYH+/KagrUsu7zsXNhOu5OQpy6wsKje61g7gv4XLL"
            + "yfm5ypyVr8MH7AYOlNfp7yPqSBNtIeibiMHon8FZrQuVxKj7WkBoodvwFe6Grj2p0VFSvtvIBS51NcNEuxG7SJFuqWfUXNGf8oWN"
            + "ZAPpsQEWZChLXO5NJBM9yZ4rL0lJE1nAX0DdcQffDX24K+m0cE274EmLr0J+Czvm0rQZ8u9Dx/DcaAr79+A/k/yA5WSDmuCCXX9S"
            + "oxbJPGQ9dMzvTyz4HExF9XeZa0tAVxbRg2CP0Ed0kkXoS4XfoCh7gl5mUt6lJPfpV9AGk3hQ0a6ifwBNVW+qdhZHGmPsRJVz4EFy"
            + "Gq2D+4Sts07QITpPD+kCTcs7Rh8e1xCF0WtVTp62FPcp3Wbd4D4OuFV2Gec/D7jf6bK6Uox+Rn3yXBtJXyeAY/SsovuB43RF0TO0"
            + "TU8h7lHaoAQdoh7gdroKfBJ1D1IH5YFjwDlF5wL6IpmoK7y2/16tM/kdarfytOp+AFcnnHzZ4tfI5sIThp033DwNFbM8n+f5foEv"
            + "ny0LToNOsWRa3B3mNncNUa+qUnOeUeA1eYpny4WCkbXqZLN8MW0scrE6i5jefveGMB17llvGiqLq9LNlW5hFLs2gypqWKVZrWv9+"
            + "UoGLhXFuF8QSWXyZWzQJ22U+apfKIpG3LEqveoIXKQ2lTfPc9RCEEjnhuIEqkTKNgu14wsx5FVEQOlHpQJq7y2aOe0F9CIwOgp0w"
            + "c67jOYsClnnebxvWqmd6te5kDBcJejSVfYfnBA1zgUREfY40UzZkYf4DbKht6u3Y2PZPk/1ft97/9q22FyYprDMWDenEmkC0tSl8"
            + "KtSsZNHo9rvtuzvPPZjRItEwsWhU/rVGWfDonZYXNqMdu+4apUnHHlrJ8ZLsc2bJdW55DHbN6pKEJT7P1J3VcKC137KcWxNlS5gl"
            + "i0PQMmovcdfELcBfIS5oA4jv4zOdNdquzKNGI6OznlsYdNyUZU0Ypk1FL+e4nKsPKWG3Ez7i9J8BppI57k/RPXLZzmQDeWV23MBw"
            + "ydTNr4zWCzxPaVoAHqJZUKOYtJPgR4Ff9acufRf+7Y9G0+aVurm+fyynVOR5MsiFHxPvPYdPmxbxBko4p05loDUg9aA3SMDOAefD"
            + "ZnhLPprIScDKhLzQwNOGsklWf3opK3tAl9RLVLFPYXl4uaSf0p44uupZtM52HsuFdc0miRextuSMjsNe5iCUrY3c8QgAF8GTomSM"
            + "5SDTEpXBJ/B2WmrudancxqEtqJODiFSiVZVdgZZIBHmNqDhTgdwM4lTytP9yvF5V3zT8OJCV0QdxoMr9Nb6ozvTDwoNlEV21kKH+"
            + "yHOP4V8A3f8fau35x634P8Kfu0nRLwAOAAA=";

        private static byte[] Unpack(string gzipped)
        {
            using (var gzip = new GZipStream(new MemoryStream(Convert.FromBase64String(gzipped)), CompressionMode.Decompress))
            using (var image = new MemoryStream())
            {
                gzip.CopyTo(image);
                return image.ToArray();
            }
        }

        // #14: a member a .spy needs appears in a rebuilt DLL.
        [Test]
        public void Identity_MemberAdded_Changes()
        {
            Assert.AreNotEqual(
                SharpyAssemblyMetadata.Identity(Unpack(Baseline)),
                SharpyAssemblyMetadata.Identity(Unpack(MemberAdded)));
        }

        // The edit also moves Get's address, the literal and the module version id.
        [Test]
        public void Identity_OnlyAMethodBodyEdited_Same()
        {
            CollectionAssert.AreNotEqual(Unpack(Baseline), Unpack(BodyEdited));
            Assert.AreEqual(
                SharpyAssemblyMetadata.Identity(Unpack(Baseline)),
                SharpyAssemblyMetadata.Identity(Unpack(BodyEdited)));
        }

        [Test]
        public void Identity_NotAnAssembly_HashOfTheBytes()
        {
            Assert.AreNotEqual(
                SharpyAssemblyMetadata.Identity(new byte[] { 1 }),
                SharpyAssemblyMetadata.Identity(new byte[] { 2 }));
        }

        [Test]
        public void OnDisk_FileRebuiltAtTheSamePath_ReadAgain()
        {
            string path = Path.GetTempFileName();

            try
            {
                File.WriteAllBytes(path, Unpack(Baseline));
                string before = SharpyAssemblyMetadata.IdentityOnDisk(path);
                Assert.AreEqual(before, SharpyAssemblyMetadata.IdentityOnDisk(path));

                // The same length: only the write time says it is another build.
                File.WriteAllBytes(path, Unpack(MemberAdded));
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
                Assert.AreNotEqual(before, SharpyAssemblyMetadata.IdentityOnDisk(path));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Test]
        public void OnDisk_MissingFile_NoDependenciesAndAnIdentity()
        {
            CollectionAssert.IsEmpty(SharpyAssemblyMetadata.DependenciesOnDisk("/no/such/Assembly.dll"));
            Assert.AreEqual("missing", SharpyAssemblyMetadata.IdentityOnDisk("/no/such/Assembly.dll"));
        }
    }
}
