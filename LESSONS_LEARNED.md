# Maintenance notes

A successful transfer can move an old binary. Rebuild both programs from the same verified source and keep the source archive separate from build output. Exercise interrupted replacements and undo against temporary data in Tests/Program.cs. For each new problem, record the symptom, fixture, fix and test that catches a recurrence.

## Selection before manifest validation

An unused edition with no public manifest prevented the entire download. The synthetic fixture “An inaccessible alternative without a public manifest cannot block the licensed edition” reproduced the error on 1.2.7. Enumerate platform candidates first. Validate manifests only for the eligible set, fail on an accessible missing manifest and treat transient errors separately from access denials.

Keep package boundaries as well as the union of grants. Complementary packages can each supply required files. Matching sizes prove neither edition equivalence nor integrity. “Conflicting licensed editions require an explicit choice of complete plans” and “An additional licensed base depot still blocks automatic updates” cover both sides of that decision.

A full export must work again after Client import. “Client export and the next Server lookup ignore inaccessible base editions and keep DLC routes” covers the former additional-depot failure. The generated-installation repair fixture then corrupts one byte without changing file length and exercises a repair and rescan.
