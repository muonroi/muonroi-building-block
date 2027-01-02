Generated 2026-12-28 in Docker competitor harness (/tmp/pdf-vs) from the same
Vietnamese invoice HTML: itext-invoice.pdf = iText pdfHTML 6.3.4,
chromium-invoice.pdf = Chromium headless print-to-PDF,
questpdf-invoice.pdf = QuestPDF 2025.12 code-first equivalent.
Used only as parser fixtures for existing-PDF manipulation tests.

merge-a.pdf / merge-b.pdf and secret-*.pdf generated 2026-12-29 with
pikepdf 10.20.0 (qpdf 11.3.0) in an isolated Docker container by
generate_fixtures.py in this directory: two 2-page documents with
outlines, GoTo/URI links, hierarchical AcroForm fields and a colliding
named destination, plus the same 2-page document encrypted as RC4-40 R2,
RC4-128 R3/R4, AES-128 R4 (incl. cleartext metadata), AES-256 R5/R6 and
empty-user-password R6 (user password "user-pw", owner "owner-pw").
