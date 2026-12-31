#!/system/bin/sh
# The manager's action is a read-only check. It never starts a sharing session.
MODDIR=${0%/*}
[ "$MODDIR" != "$0" ] || MODDIR=.
echo "CommShare Receiver 0.1.0-lab"
/system/bin/sh "$MODDIR/lease.sh" --check
