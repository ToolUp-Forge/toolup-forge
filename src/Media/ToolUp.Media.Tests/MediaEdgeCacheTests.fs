// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Media.Tests.MediaEdgeCacheTests

open Expecto
open ToolUp.Platform
open ToolUp.MediaLibrary
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

// The media library's edge-cache declarations: which response class gets which
// header, the paths a purge covers, and the two postures the config validator
// refuses.

let private mediaDeclarationTests =
    testList "MediaEdgeCacheOptions" [
        test "the DEFAULT declares nothing, on every class (GP 11)" {
            let d = MediaEdgeCacheOptions.defaults
            Expect.equal d.Segment EdgeCacheUnset "segment"
            Expect.equal d.Manifest EdgeCacheUnset "manifest"
            Expect.equal d.Poster EdgeCacheUnset "poster"
            Expect.equal d.Original EdgeCacheUnset "original"

            Expect.equal
                MediaLibraryOptions.defaults.EdgeCache
                MediaEdgeCacheOptions.defaults
                "and the shipped library options carry it"
        }

        test "edgeCacheabilityForDerived routes each extension to its class" {
            let options = {
                MediaLibraryOptions.defaults with
                    EdgeCache = {
                        Segment = EdgePublic(1, 2)
                        Manifest = EdgePrivate 3
                        Poster = EdgeNoStore
                        Original = EdgeCacheUnset
                    }
            }

            let forFile = MediaLibraryOptions.edgeCacheabilityForDerived options
            Expect.equal (forFile "index.m3u8") (EdgePrivate 3) "manifest"
            Expect.equal (forFile "INDEX.M3U8") (EdgePrivate 3) "manifest, case-insensitively"
            Expect.equal (forFile "seg0.ts") (EdgePublic(1, 2)) "segment"
            Expect.equal (forFile "seg0.m4s") (EdgePublic(1, 2)) "fmp4 segment"
            Expect.equal (forFile "poster.jpg") EdgeNoStore "poster"
            Expect.equal (forFile "something.bin") EdgeNoStore "an unrecognised derived artefact takes the poster class"
        }

        test "the worked postures differ in exactly one place — the manifest" {
            // The encrypted posture is the unencrypted one with the
            // manifest withdrawn, because a rewritten manifest may carry
            // the requesting viewer's token. Asserted so a later edit
            // that "tidies" them together fails here rather than in
            // someone's CDN.
            Expect.equal
                MediaEdgeCacheOptions.cdnEncrypted.Segment
                MediaEdgeCacheOptions.cdnUnencrypted.Segment
                "segments cache identically — they are ciphertext, never rewritten"

            Expect.equal MediaEdgeCacheOptions.cdnEncrypted.Manifest EdgeCacheUnset "the encrypted manifest is withheld"

            Expect.notEqual
                MediaEdgeCacheOptions.cdnUnencrypted.Manifest
                EdgeCacheUnset
                "and the unencrypted one is not"
        }

        test "NEITHER worked posture makes the original shared-cacheable" {
            let isPublic =
                function
                | EdgePublic _ -> true
                | _ -> false

            Expect.isFalse (isPublic MediaEdgeCacheOptions.cdnUnencrypted.Original) "unencrypted"
            Expect.isFalse (isPublic MediaEdgeCacheOptions.cdnEncrypted.Original) "encrypted"
        }
    ]

let private mediaRefusalTests =
    testList "MediaConfigValidator edge refusals" [
        test "the shipped defaults are accepted" {
            Expect.isNone
                (MediaConfigValidator.edgeCacheabilityRefusal MediaLibraryOptions.defaults)
                "declaring nothing is always safe"
        }

        test "a PUBLIC original is refused — both routes serving it are gated" {
            let options = {
                MediaLibraryOptions.defaults with
                    EdgeCache = {
                        MediaEdgeCacheOptions.defaults with
                            Original = EdgePublic(60, 60)
                    }
            }

            match MediaConfigValidator.edgeCacheabilityRefusal options with
            | Some message -> Expect.stringContains message "EdgeCache.Original" "the message names the field"
            | None -> failtest "a shared cache holding a scope-gated response must be refused"
        }

        test "a PRIVATE original is accepted" {
            let options = {
                MediaLibraryOptions.defaults with
                    EdgeCache = {
                        MediaEdgeCacheOptions.defaults with
                            Original = EdgePrivate 30
                    }
            }

            Expect.isNone
                (MediaConfigValidator.edgeCacheabilityRefusal options)
                "a browser may hold it; a shared cache may not"
        }

        test "a PUBLIC manifest is refused ONLY when encryption is on" {
            let publicManifest = {
                MediaEdgeCacheOptions.defaults with
                    Manifest = EdgePublic(60, 60)
            }

            let unencrypted = {
                MediaLibraryOptions.defaults with
                    EdgeCache = publicManifest
                    EncryptHlsByDefault = false
            }

            let encrypted = {
                unencrypted with
                    EncryptHlsByDefault = true
            }

            Expect.isNone
                (MediaConfigValidator.edgeCacheabilityRefusal unencrypted)
                "an unencrypted manifest is returned byte-for-byte and is safe to cache"

            match MediaConfigValidator.edgeCacheabilityRefusal encrypted with
            | Some message ->
                Expect.stringContains message "EdgeCache.Manifest" "names the field"
                Expect.stringContains message "token" "and says why — the rewritten key URI can carry a viewer's token"
            | None -> failtest "an encrypted manifest is rewritten per request and must not be shared-cached"
        }

        test "the worked CDN postures both pass their own validator" {
            let unencrypted = {
                MediaLibraryOptions.defaults with
                    EdgeCache = MediaEdgeCacheOptions.cdnUnencrypted
                    EncryptHlsByDefault = false
            }

            let encrypted = {
                MediaLibraryOptions.defaults with
                    EdgeCache = MediaEdgeCacheOptions.cdnEncrypted
                    EncryptHlsByDefault = true
            }

            Expect.isNone (MediaConfigValidator.edgeCacheabilityRefusal unencrypted) "cdnUnencrypted"
            Expect.isNone (MediaConfigValidator.edgeCacheabilityRefusal encrypted) "cdnEncrypted"
        }
    ]

let private mediaEdgePathTests =
    testList "MediaEdgePaths" [
        test "the derived prefix covers every rendition file of one item" {
            Expect.equal (MediaEdgePaths.derivedPrefix (MediaId "abc")) "/api/media/hls/abc/" "prefix"
        }

        test "the original paths are exactly the two routes that serve it" {
            Expect.equal
                (MediaEdgePaths.originalPaths (MediaId "abc"))
                [ "/api/media/stream/abc"; "/media/signed/abc" ]
                "both routes"
        }

        test "the derived prefix is a prefix OF the hls route, and does not collide with the key route" {
            // `/api/media/hls-key/` must never be swept by a purge of
            // `/api/media/hls/` — a purge is harmless there, but a
            // collision in the other direction (a key route that looked
            // like a rendition path) would not be.
            let prefix = MediaEdgePaths.derivedPrefix (MediaId "abc")

            Expect.isFalse
                (HlsKeyDelivery.RoutePrefix.StartsWith prefix)
                "the key route is not under the derived prefix"
        }
    ]

let tests =
    testList "EdgeCache (Phase 472)" [ mediaDeclarationTests; mediaRefusalTests; mediaEdgePathTests ]