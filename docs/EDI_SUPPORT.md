# X12 support

SyncForge reads the 00401 ISA and 004010 GS profiles used in the supplied synthetic samples. It derives element, component, and segment delimiters from the fixed ISA positions. ISA/IEA, GS/GE, and ST/SE controls are paired. GE and IEA must each declare one child, and SE must count the complete transaction including ST and SE. The parser expects one group containing one transaction. Sender and recipient identifiers are restricted to a safe subset for 997 generation.

| Transaction | Modeled segments and values |
| --- | --- |
| 850 | BEG order ID and date, CUR currency, N1 buyer/supplier identifiers and ship-to N3/N4 address, PO1 quantity, unit price, and product ID |
| 856 | BSN shipment ID and date, PRF order reference, optional TD5 carrier and REF tracking, ordered HL shipment/order/package/item loops, MAN package marks, N1/N3/N4 origin/destination, and LIN/SN1 item details |
| 810 | BIG invoice ID, order reference, and date, optional CUR, IT1 lines, optional TXI tax, TDS amount scaled from cents |
| 997 | AK1 group control, AK2 transaction control, paired AK5/AK9 accepted or rejected status |

The examples include supporting CTT and HL segments. The 856 subset supports one shipment and one order with parent-referenced package and item descendants. Multi-order interchanges, wider qualifier profiles, composite elements, and unused-segment semantic validation remain outside the supported subset. Missing required modeled fields fail validation. Sender/recipient and group/transaction identities must be recoverable before a rejected 997 can be generated. Structurally unreadable envelopes are visible as validation failures. The generated 997 reverses sender and recipient and uses deterministic control numbers for the demo profile.

## Scoped outbound downloads

An authorized user can send `POST /api/transactions/{id}/generate-x12` for a scoped canonical purchase order, shipment, or invoice. Supply `sender`, `recipient`, `controlNumber`, an explicit UTC `timestamp`, and `unit` (`EA` is the demo example). The supplied UTC time also supplies BSN04 for a generated 856. The API returns an EDI attachment and leaves delivery scheduling to the existing pipeline. Generation targets one interchange, group, and transaction using the synthetic 004010 test profile. The builder uses supplied and canonical values, rejects unsafe element characters, and rejects fractional invoice cents. The acknowledgment pipeline continues generating accepted or rejected 997s from eligible inbound X12 messages. Validate customer-specific implementation guides and routing before interoperability claims.
