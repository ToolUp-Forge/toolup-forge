module MyDataPlatform.Server.Knowledge

open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.KnowledgeBase.Server

// ─── What the knowledge base answers from ─────────────────────────
//
// One declared collection over a glossary the application ships beside
// itself. Declaring it is what scopes retrieval: the knowledge base
// answers from the collections the composition names, and a narrative
// reads only the collections it lists. The file is pinned by the hash of
// its raw bytes, so the server refuses to start on a glossary that is not
// the one named here (`.gitattributes` keeps its line endings, and so its
// hash, the same on every checkout).
//
// Only a declared file can be cited. Real documents do not enter by being
// committed here: upload them through the knowledge base, which holds
// them under the uploader's own scope and never in this repository.

/// The collection's id, which a narrative lists to read it.
[<Literal>]
let GlossaryId = "glossary"

/// The glossary's path beside the binary.
[<Literal>]
let GlossaryFile = "knowledge/trading-glossary.md"

/// `sha256:` and the SHA-256 of `knowledge/trading-glossary.md`'s raw bytes.
/// Update it in the same commit as the glossary.
[<Literal>]
let GlossaryHash =
    "sha256:d7eb7fde176c88500f528ef54aa82a08df0b1ff45a423ac1fe48ba5f19bdab06"

let glossary: KnowledgeCollections.KnowledgeCollection = {
    Id = GlossaryId
    DisplayName = "Trading glossary"
    Description =
        "What the trading terms and the events that explain a movement mean. Context only: it never supplies a figure."
    Sources = [
        KnowledgeCollections.KnowledgeCollectionSource.Files [
            {
                Source = GlossaryFile
                ContentHash = GlossaryHash
            }
        ]
    ]
    Audience = KnowledgeCollections.KnowledgeCollectionAudience.Authenticated
}

/// Declare the collection.
let compose (app: ServerApp) : ServerApp =
    app |> AICompose.withCollections [ glossary ]