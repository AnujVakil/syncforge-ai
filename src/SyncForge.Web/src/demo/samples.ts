import order from '../../../../samples/json/supplier-purchase-order.json?raw';
import unfamiliar from '../../../../samples/json/unfamiliar-purchase-order.json?raw';
import shipment from '../../../../samples/xml/carrier-shipment.xml?raw';
import csv from '../../../../samples/csv/warehouse-shipment.csv?raw';
import invalid from '../../../../samples/invalid/malformed-shipment.xml?raw';
import x850 from '../../../../samples/edi/PurchaseOrder-retail.edi?raw';
import x856 from '../../../../samples/edi/Shipment-retail.edi?raw';
import x810 from '../../../../samples/edi/Invoice-retail.edi?raw';
import x997 from '../../../../samples/edi/Acknowledgment-retail.edi?raw';

export const samples = [
  { id: 'json', name: 'Supplier order (JSON)', type: 'PurchaseOrder', partnerId: 'supplier', content: order },
  { id: 'unfamiliar', name: 'Unfamiliar supplier order (JSON)', type: 'PurchaseOrder', partnerId: 'supplier', content: unfamiliar },
  { id: 'xml', name: 'Carrier shipment (XML)', type: 'Shipment', partnerId: 'carrier', content: shipment },
  { id: 'csv', name: 'Warehouse shipment (CSV)', type: 'Shipment', partnerId: 'warehouse', content: csv },
  { id: 'bad-xml', name: 'Malformed shipment (XML)', type: 'Shipment', partnerId: 'carrier', content: invalid },
  { id: '850', name: 'X12 850 purchase order', type: 'PurchaseOrder', partnerId: 'retail', content: x850 },
  { id: '856', name: 'X12 856 ship notice', type: 'Shipment', partnerId: 'retail', content: x856 },
  { id: '810', name: 'X12 810 invoice', type: 'Invoice', partnerId: 'retail', content: x810 },
  { id: '997', name: 'X12 997 acknowledgment', type: 'Acknowledgment', partnerId: 'retail', content: x997 },
];
