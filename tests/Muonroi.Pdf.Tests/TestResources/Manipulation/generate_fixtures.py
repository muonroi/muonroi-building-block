#!/usr/bin/env python3
"""Generate manipulation fixtures with pikepdf (oracle). Run in pdf-oracle container.
Passwords: user='user-pw', owner='owner-pw' for all encrypted fixtures."""
import pikepdf
from pikepdf import Name, Dictionary, Array, String, Stream

OUT = "/out"

def make_doc(label, dest_page_for_chapter1):
    pdf = pikepdf.Pdf.new()
    font = pdf.make_indirect(Dictionary(Type=Name.Font, Subtype=Name.Type1,
                                        BaseFont=Name.Helvetica, Encoding=Name.WinAnsiEncoding))
    pages = []
    for i in (1, 2):
        content = (f"BT /F1 20 Tf 72 720 Td ({label} page {i}) Tj ET\n"
                   f"BT /F1 12 Tf 72 690 Td (Body text {label} {i}) Tj ET\n").encode()
        page = pdf.add_blank_page(page_size=(612, 792))
        page.Contents = pdf.make_stream(content)
        page.Resources = Dictionary(Font=Dictionary(F1=font))
        pages.append(page)
    # Named destination "chapter1" (same name in both docs -> collision on merge)
    dest = Array([pages[dest_page_for_chapter1].obj, Name.XYZ, 0, 792, None])
    pdf.Root.Names = Dictionary(Dests=Dictionary(
        Names=Array([String("chapter1"), dest])))
    # Link annotations on page 1: GoTo named dest + URI; page 2: GoTo direct to page 1
    link_named = pdf.make_indirect(Dictionary(
        Type=Name.Annot, Subtype=Name.Link, Rect=Array([72, 640, 300, 660]),
        Border=Array([0, 0, 1]), A=Dictionary(S=Name.GoTo, D=String("chapter1"))))
    link_uri = pdf.make_indirect(Dictionary(
        Type=Name.Annot, Subtype=Name.Link, Rect=Array([72, 610, 300, 630]),
        Border=Array([0, 0, 1]),
        A=Dictionary(S=Name.URI, URI=String(f"https://example.com/{label.lower()}"))))
    link_direct = pdf.make_indirect(Dictionary(
        Type=Name.Annot, Subtype=Name.Link, Rect=Array([72, 640, 300, 660]),
        Border=Array([0, 0, 1]),
        A=Dictionary(S=Name.GoTo, D=Array([pages[0].obj, Name.Fit]))))
    # AcroForm: hierarchical field customer.name (collides across docs) + notes
    def text_widget(field, rect, page):
        return pdf.make_indirect(Dictionary(
            Type=Name.Annot, Subtype=Name.Widget, FT=Name.Tx, Rect=Array(rect),
            Parent=field, P=page.obj, DA=String("/Helv 12 Tf 0 g"), F=4))
    name_field = pdf.make_indirect(Dictionary(T=String("name"), FT=Name.Tx,
                                              V=String(f"{label} Customer")))
    widget1 = text_widget(name_field, [72, 560, 300, 585], pages[0])
    name_field.Kids = Array([widget1])
    customer = pdf.make_indirect(Dictionary(T=String("customer"),
                                            Kids=Array([name_field])))
    name_field.Parent = customer
    notes = pdf.make_indirect(Dictionary(T=String("notes"), FT=Name.Tx,
                                         V=String(f"{label} notes")))
    widget2 = text_widget(notes, [72, 520, 300, 545], pages[0])
    notes.Kids = Array([widget2])
    pages[0].Annots = Array([link_named, link_uri, widget1, widget2])
    pages[1].Annots = Array([link_direct])
    pdf.Root.AcroForm = Dictionary(
        Fields=Array([customer, notes]),
        DA=String("/Helv 12 Tf 0 g"),
        DR=Dictionary(Font=Dictionary(Helv=font)))
    # Outlines: Chapter 1 (open, child Section) + Chapter 2
    with pdf.open_outline() as ol:
        ch1 = pikepdf.OutlineItem(f"{label} Chapter 1", 0)
        ch1.children.append(pikepdf.OutlineItem(f"{label} Section 1.1", 1))
        ol.root.append(ch1)
        ol.root.append(pikepdf.OutlineItem(f"{label} Chapter 2", 1))
    with pdf.open_metadata() as m:
        m["dc:title"] = f"{label} Document"
    pdf.docinfo["/Title"] = f"{label} Document"
    pdf.docinfo["/Author"] = "Fixture Generator"
    return pdf

def make_secret():
    pdf = pikepdf.Pdf.new()
    font = pdf.make_indirect(Dictionary(Type=Name.Font, Subtype=Name.Type1,
                                        BaseFont=Name.Helvetica, Encoding=Name.WinAnsiEncoding))
    for i in (1, 2):
        page = pdf.add_blank_page(page_size=(612, 792))
        page.Contents = pdf.make_stream(
            f"BT /F1 20 Tf 72 720 Td (Secret Alpha page {i}) Tj ET".encode())
        page.Resources = Dictionary(Font=Dictionary(F1=font))
    pdf.docinfo["/Title"] = "Secret Alpha"
    return pdf

make_doc("Alpha", 1).save(f"{OUT}/merge-a.pdf")
make_doc("Beta", 0).save(f"{OUT}/merge-b.pdf")

secret = make_secret()
secret.save(f"{OUT}/secret-plain.pdf")
# pikepdf R values: 2=RC4-40, 3=RC4-128, 4=AES-128 (allow aes), 5/6=AES-256
for r, name, aes in [(2, "rc4-40-r2", False), (3, "rc4-128-r3", False),
                     (4, "rc4-128-r4", False), (4, "aes128-r4", True),
                     (5, "aes256-r5", True), (6, "aes256-r6", True)]:
    make_secret().save(f"{OUT}/secret-{name}.pdf",
                       encryption=pikepdf.Encryption(user="user-pw", owner="owner-pw", R=r,
                                                     aes=aes, metadata=(r >= 4 and aes)))
# AES-128 R4 with cleartext metadata (/EncryptMetadata false)
make_secret().save(f"{OUT}/secret-aes128-cleartext-metadata.pdf",
                   encryption=pikepdf.Encryption(user="user-pw", owner="owner-pw", R=4,
                                                 aes=True, metadata=False))
# Empty user password, owner set (permissions-only protection), AES-256 R6
make_secret().save(f"{OUT}/secret-empty-user-r6.pdf",
                   encryption=pikepdf.Encryption(user="", owner="owner-pw", R=6))
print("done")
